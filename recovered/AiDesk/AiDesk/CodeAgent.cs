using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace AiDesk
{
	internal sealed class ErrorLocation
	{
		public string FilePath;
		public int LineNumber;
		public string ErrorCode;
		public string Summary;
	}

	internal sealed class SandboxRunResult
	{
		public bool Passed;
		public string SkippedReason;
		public int ExitCode;
		public string Stdout;
		public string Stderr;
		public string CommandSummary;
		public bool TimedOut;
	}

	internal sealed class CodeActionOutcome
	{
		public string CleanedResponse;
		public List<string> TouchedFiles = new List<string>();
		public List<string> Errors = new List<string>();
		public List<string> VerificationLogs = new List<string>();
		public bool VerificationSkipped;
		public bool VerificationPassed
		{
			get { return !VerificationSkipped && Errors.Count == 0 && VerificationLogs.Count > 0; }
		}
		public string ErrorFingerprint;
	}

	/// <summary>
	/// 本地代码生成、最小 Search/Replace Diff 补丁、自动快照撤销、多语言堆栈精准切片与隔离沙箱校验引擎。
	/// </summary>
	internal static class CodeAgent
	{
		private static readonly Stack<KeyValuePair<string, string>> codeUndoStack = new Stack<KeyValuePair<string, string>>();

		public static bool HasUndoSnapshot
		{
			get { return codeUndoStack.Count > 0; }
		}

		public static string SaveCodeSnapshot(string root, string targetPath)
		{
			if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
			{
				return null;
			}
			string snapDir = Path.Combine(root, "data", "code-snapshots");
			Directory.CreateDirectory(snapDir);
			string snapName = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff_") + Path.GetFileName(targetPath);
			string snapPath = Path.Combine(snapDir, snapName);
			File.Copy(targetPath, snapPath, true);
			codeUndoStack.Push(new KeyValuePair<string, string>(targetPath, snapPath));
			return snapPath;
		}

		public static bool UndoLastCodeChange(out string restoredPath)
		{
			restoredPath = null;
			while (codeUndoStack.Count > 0)
			{
				KeyValuePair<string, string> entry = codeUndoStack.Pop();
				if (File.Exists(entry.Value))
				{
					string dir = Path.GetDirectoryName(entry.Key);
					if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
					File.Copy(entry.Value, entry.Key, true);
					restoredPath = entry.Key;
					return true;
				}
			}
			return false;
		}

		// =========================================================================
		// 1. 多语言报错堆栈精准解析 + 上下文切片 (±25 行) + 高频坑位诊断提示
		// =========================================================================

		public static List<ErrorLocation> ParseErrorLocations(string errorText)
		{
			List<ErrorLocation> list = new List<ErrorLocation>();
			if (string.IsNullOrWhiteSpace(errorText))
			{
				return list;
			}
			// 防止超长无换行 stderr（如 128KB 刷屏）触发正则二次方回溯卡死：仅保留头尾 8KB 并跳过单行超 2048 字符的噪声行
			string bounded = errorText;
			if (bounded.Length > 16384)
			{
				bounded = bounded.Substring(0, 8192) + "\n" + bounded.Substring(bounded.Length - 8192);
			}
			StringBuilder safeLines = new StringBuilder();
			string[] rawLines = bounded.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			for (int i = 0; i < rawLines.Length; i++)
			{
				if (rawLines[i].Length <= 2048)
				{
					safeLines.AppendLine(rawLines[i]);
				}
			}
			string scanText = safeLines.ToString();
			if (string.IsNullOrWhiteSpace(scanText))
			{
				return list;
			}
			HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			// Python: File "C:\path\foo.py", line 42
			foreach (Match m in Regex.Matches(scanText, @"File\s+""([^""]+)"",\s*line\s+(\d+)", RegexOptions.IgnoreCase))
			{
				AddUniqueLocation(list, seen, m.Groups[1].Value, SafeInt(m.Groups[2].Value), "PY", m.Value);
			}
			// C# csc.exe: Foo.cs(42,15): error CS0246: ...
			foreach (Match m in Regex.Matches(scanText, @"([^\r\n:""<>|]+\.cs)\((\d+),\d+\):\s*error\s+(CS\d+):([^\r\n]+)", RegexOptions.IgnoreCase))
			{
				AddUniqueLocation(list, seen, m.Groups[1].Value.Trim(), SafeInt(m.Groups[2].Value), m.Groups[3].Value, m.Groups[4].Value.Trim());
			}
			// JS / TS / Node / GCC: foo.js:42:10 or foo.c:42:5: error:
			foreach (Match m in Regex.Matches(scanText, @"([^\s\(\)""'<>|]+\.(?:js|ts|jsx|tsx|py|c|cpp|h|java|go)):(\d+)(?::\d+)?", RegexOptions.IgnoreCase))
			{
				AddUniqueLocation(list, seen, m.Groups[1].Value.Trim(), SafeInt(m.Groups[2].Value), "LINE", m.Value);
			}
			return list;
		}

		private static void AddUniqueLocation(List<ErrorLocation> list, HashSet<string> seen, string file, int line, string code, string summary)
		{
			if (string.IsNullOrWhiteSpace(file) || line <= 0) return;
			string key = file + ":" + line;
			if (seen.Add(key))
			{
				list.Add(new ErrorLocation { FilePath = file, LineNumber = line, ErrorCode = code, Summary = summary });
			}
		}

		private static int SafeInt(string s)
		{
			int v;
			return int.TryParse(s, out v) ? v : 0;
		}

		public static string BuildErrorAnchoredContext(string errorText, IEnumerable<string> knownFilePaths)
		{
			if (string.IsNullOrWhiteSpace(errorText))
			{
				return null;
			}
			List<ErrorLocation> locs = ParseErrorLocations(errorText);
			List<string> hints = DetectDiagnosticHints(errorText);
			if (locs.Count == 0 && hints.Count == 0)
			{
				return null;
			}

			List<string> candidates = (knownFilePaths != null) ? new List<string>(knownFilePaths) : new List<string>();
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("[报错堆栈精准定位上下文（自动切片，高优先级排错依据）]");

			if (hints.Count > 0)
			{
				sb.AppendLine("【高频报错诊断提示】");
				foreach (string h in hints) sb.AppendLine("- " + h);
			}

			int slicedCount = 0;
			foreach (ErrorLocation loc in locs)
			{
				if (slicedCount >= 3) break;
				string resolved = ResolveExistingFile(loc.FilePath, candidates);
				if (string.IsNullOrEmpty(resolved)) continue;
				try
				{
					string[] lines = File.ReadAllLines(resolved, Encoding.UTF8);
					int start = Math.Max(1, loc.LineNumber - 25);
					int end = Math.Min(lines.Length, loc.LineNumber + 25);
					sb.AppendFormat("\r\n【报错定位：{0} 第 {1} 行（展示 {2}~{3} 行）】\r\n", Path.GetFileName(resolved), loc.LineNumber, start, end);
					for (int ln = start; ln <= end; ln++)
					{
						string marker = (ln == loc.LineNumber) ? ">>> " : "    ";
						sb.AppendFormat("{0}{1,4} | {2}\r\n", marker, ln, lines[ln - 1]);
					}
					slicedCount++;
				}
				catch
				{
				}
			}

			return (slicedCount > 0 || hints.Count > 0) ? sb.ToString().Trim() : null;
		}

		private static string ResolveExistingFile(string rawPath, List<string> knownFiles)
		{
			if (!string.IsNullOrWhiteSpace(rawPath) && File.Exists(rawPath))
			{
				return rawPath;
			}
			string fileName = Path.GetFileName(rawPath ?? "");
			if (!string.IsNullOrEmpty(fileName) && knownFiles != null)
			{
				foreach (string f in knownFiles)
				{
					if (!string.IsNullOrEmpty(f) && File.Exists(f) && string.Equals(Path.GetFileName(f), fileName, StringComparison.OrdinalIgnoreCase))
					{
						return f;
					}
				}
			}
			return null;
		}

		private static List<string> DetectDiagnosticHints(string err)
		{
			List<string> hints = new List<string>();
			if (err.IndexOf("UnicodeDecodeError", StringComparison.OrdinalIgnoreCase) >= 0 || err.IndexOf("gbk", StringComparison.OrdinalIgnoreCase) >= 0)
				hints.Add("Windows 中文编码问题：读写文件请显式指定 encoding='utf-8'（或 errors='replace'）。");
			if (err.IndexOf("IndentationError", StringComparison.OrdinalIgnoreCase) >= 0 || err.IndexOf("TabError", StringComparison.OrdinalIgnoreCase) >= 0)
				hints.Add("Python 缩进错误：统一使用 4 个空格，禁止 Tab 与空格混用。");
			if (err.IndexOf("CS0246", StringComparison.OrdinalIgnoreCase) >= 0 || err.IndexOf("CS0103", StringComparison.OrdinalIgnoreCase) >= 0)
				hints.Add("C# 缺少命名空间或符号未定义：检查顶部 using 指令或使用完整命名空间（如 System.Diagnostics.Process）。");
			if (err.IndexOf("NullReferenceException", StringComparison.OrdinalIgnoreCase) >= 0 || err.IndexOf("NoneType", StringComparison.OrdinalIgnoreCase) >= 0)
				hints.Add("空引用异常：在访问属性或下标前增加 null/None 判空保护。");
			if (err.IndexOf("ZeroDivisionError", StringComparison.OrdinalIgnoreCase) >= 0)
				hints.Add("除零异常：在除法运算前检查分母是否为 0。");
			if (err.IndexOf("KeyError", StringComparison.OrdinalIgnoreCase) >= 0 || err.IndexOf("IndexError", StringComparison.OrdinalIgnoreCase) >= 0)
				hints.Add("越界或键缺失：字典取值改用 .get(key, default)，列表访问前检查长度边界。");
			if (err.IndexOf("ModuleNotFoundError", StringComparison.OrdinalIgnoreCase) >= 0)
				hints.Add("缺少第三方模块：优先改用 Python 标准库实现，避免依赖未安装的外部包。");
			return hints;
		}

		// =========================================================================
		// 2. <code_action> 执行器：create_file / patch_file (最小 Diff) / run_code
		// =========================================================================

		public static CodeActionOutcome ProcessModelCodeActions(string root, string modelResponse, IEnumerable<string> attachmentPaths)
		{
			CodeActionOutcome outcome = new CodeActionOutcome { CleanedResponse = modelResponse };
			if (string.IsNullOrWhiteSpace(modelResponse))
			{
				return outcome;
			}
			MatchCollection matches = Regex.Matches(modelResponse, @"<code_action>\s*(\{[\s\S]*?\})\s*</code_action>", RegexOptions.IgnoreCase);
			if (matches.Count == 0)
			{
				return outcome;
			}

			List<string> knownFiles = (attachmentPaths != null) ? new List<string>(attachmentPaths) : new List<string>();
			string workspaceDir = Path.Combine(root, "data", "workspace");
			Directory.CreateDirectory(workspaceDir);
			JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 67108864 };
			string cleaned = modelResponse;

			foreach (Match m in matches)
			{
				string json = AgentToolbox.RepairToolJson(m.Groups[1].Value);
				try
				{
					Dictionary<string, object> obj = ser.DeserializeObject(json) as Dictionary<string, object>;
					if (obj == null) throw new InvalidOperationException("code_action JSON 格式无效。");
					string action = GetStr(obj, "action").ToLowerInvariant();
					if (string.IsNullOrEmpty(action)) throw new InvalidOperationException("缺少 action 字段。");

					if (action == "create_file")
					{
						string filename = GetStr(obj, "filename");
						string content = GetStr(obj, "content");
						if (string.IsNullOrWhiteSpace(filename)) filename = "script.py";
						string outPath = ResolveSafeCodePath(workspaceDir, filename);
						Directory.CreateDirectory(Path.GetDirectoryName(outPath));
						SaveCodeSnapshot(root, outPath);
						File.WriteAllText(outPath, content ?? "", new UTF8Encoding(false));
						cleaned = cleaned.Replace(m.Value, VerifySavedFile(root, outPath, GetBool(obj, "run", false), outcome, "已生成"));
					}
					else if (action == "patch_file")
					{
						string target = GetStr(obj, "filename");
						string resolved = ResolveExistingFile(target, knownFiles);
						if (string.IsNullOrEmpty(resolved) && !string.IsNullOrEmpty(target))
						{
							string candidate = ResolveSafeCodePath(workspaceDir, target);
							if (File.Exists(candidate)) resolved = candidate;
						}
						if (string.IsNullOrEmpty(resolved) || !File.Exists(resolved))
						{
							throw new InvalidOperationException("未找到要打补丁的目标代码文件：" + target);
						}

						string original = File.ReadAllText(resolved, Encoding.UTF8);
						string updated = original;
						int appliedCount = 0;
						object editsObj;
						if (obj.TryGetValue("edits", out editsObj) && editsObj is object[])
						{
							foreach (object item in (object[])editsObj)
							{
								Dictionary<string, object> ed = item as Dictionary<string, object>;
								if (ed == null) continue;
								string search = GetStr(ed, "search");
								string replace = GetStr(ed, "replace");
								if (string.IsNullOrEmpty(search)) continue;
								string normUpdated = updated.Replace("\r\n", "\n");
								string normSearch = search.Replace("\r\n", "\n");
								int idx = normUpdated.IndexOf(normSearch, StringComparison.Ordinal);
								if (idx < 0)
								{
									throw new InvalidOperationException("patch_file 未在文件中找到匹配的 search 代码块：" + Truncate(search.Trim(), 80));
								}
								string normReplace = (replace ?? "").Replace("\r\n", "\n");
								updated = normUpdated.Substring(0, idx) + normReplace + normUpdated.Substring(idx + normSearch.Length);
								appliedCount++;
							}
						}
						if (appliedCount == 0)
						{
							throw new InvalidOperationException("patch_file 未包含任何有效的 search/replace 补丁。");
						}

						SaveCodeSnapshot(root, resolved);
						File.WriteAllText(resolved, updated, new UTF8Encoding(false));
						cleaned = cleaned.Replace(m.Value, VerifySavedFile(root, resolved, GetBool(obj, "run", false), outcome, "已完成 " + appliedCount + " 处局部补丁"));
					}
					else if (action == "run_code")
					{
						string lang = GetStr(obj, "language").ToLowerInvariant();
						string code = GetStr(obj, "code");
						if (string.IsNullOrWhiteSpace(lang)) lang = "python";
						SandboxRunResult res = RunSnippetInSandbox(root, lang, code);
						if (!res.Passed)
						{
							string errMsg = FormatSandboxFailure("snippet." + lang, res);
							outcome.Errors.Add(errMsg);
							cleaned = cleaned.Replace(m.Value, "\r\n\r\n⚠️ **沙箱运行报错**：\r\n```\r\n" + errMsg + "\r\n```");
						}
						else
						{
							string log = string.IsNullOrWhiteSpace(res.Stdout) ? "(运行成功，无标准输出)" : res.Stdout.Trim();
							outcome.VerificationLogs.Add(log);
							cleaned = cleaned.Replace(m.Value, "\r\n\r\n✅ **本地沙箱运行成功**：\r\n```\r\n" + Truncate(log, 800) + "\r\n```");
						}
					}
					else
					{
						throw new InvalidOperationException("不支持的 code_action 类型：" + action);
					}
				}
				catch (Exception ex)
				{
					outcome.Errors.Add(ex.Message);
					cleaned = cleaned.Replace(m.Value, "\r\n\r\n⚠️ **代码操作失败**：" + ex.Message);
				}
			}

			outcome.CleanedResponse = StripResidualActionTags(cleaned).Trim();
			if (outcome.Errors.Count > 0)
			{
				outcome.ErrorFingerprint = string.Join("|", outcome.Errors.ToArray()).Trim();
			}
			return outcome;
		}

		private static string VerifySavedFile(string root, string path, bool run, CodeActionOutcome outcome, string action)
		{
			outcome.TouchedFiles.Add(path);
			SandboxRunResult check = VerifyCodeFile(root, path, run);
			if (check.SkippedReason != null)
			{
				outcome.VerificationSkipped = true;
				return "\r\n\r\n" + action + " `" + path + "`。跳过校验，" + check.SkippedReason + "。";
			}
			if (!check.Passed)
			{
				string error = FormatSandboxFailure(path, check);
				outcome.Errors.Add(error);
				return "\r\n\r\n⚠️ **" + action + "，但本地校验未通过**\r\n```\r\n" + error + "\r\n```";
			}
			string log = string.IsNullOrWhiteSpace(check.Stdout) ? "校验通过 (ExitCode=0)" : check.Stdout.Trim();
			outcome.VerificationLogs.Add(Path.GetFileName(path) + ": " + log);
			return "\r\n\r\n✅ **" + action + "并通过本地校验** `" + path + "`\r\n```\r\n" + Truncate(log, 600) + "\r\n```";
		}

		/// <summary>
		/// 兜底清理任何残缺或未闭合的动作标签，防止原始 JSON 文本暴露给用户。
		/// </summary>
		internal static string StripResidualActionTags(string text)
		{
			if (string.IsNullOrEmpty(text)) return "";
			string s = Regex.Replace(text, @"<(code_action|office_action|tool_call)>[\s\S]*?</\1>", "", RegexOptions.IgnoreCase);
			s = Regex.Replace(s, @"<(code_action|office_action|tool_call)>[\s\S]*$", "", RegexOptions.IgnoreCase);
			return s;
		}

		/// <summary>
		/// 识别 C# 6+ 现代语法（字符串插值、record、顶级语句等），避免被旧版 .NET 4.0 csc.exe 误报。
		/// </summary>
		internal static bool IsModernCSharpSyntax(string code)
		{
			if (string.IsNullOrEmpty(code)) return false;
			if (code.IndexOf("$\"", StringComparison.Ordinal) >= 0 ||
				code.IndexOf("$@\"", StringComparison.Ordinal) >= 0 ||
				code.IndexOf("@$\"", StringComparison.Ordinal) >= 0)
			{
				return true;
			}
			if (Regex.IsMatch(code, @"\b(record|nint|nuint)\s+[A-Za-z_]") ||
				Regex.IsMatch(code, @"\{\s*get;\s*init;\s*\}"))
			{
				return true;
			}
			// 顶级语句（无 class / struct / interface / enum 声明）
			if (!Regex.IsMatch(code, @"\b(class|struct|interface|enum)\s+[A-Za-z_]"))
			{
				return true;
			}
			return false;
		}

		// =========================================================================
		// 3. 本地隔离沙箱验证器（内置 Python / 系统 C# csc.exe / JSON，10 秒超时防死循环）
		// =========================================================================

		public static SandboxRunResult VerifyCodeFile(string root, string filePath, bool executePython)
		{
			string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
			if (ext == ".py")
			{
				string pyExe = FindBundledPython(root);
				if (string.IsNullOrEmpty(pyExe))
				{
					return new SandboxRunResult { SkippedReason = "未检测到本地 Python 解释器", ExitCode = -1 };
				}
				string mode = executePython ? "" : "-c \"import sys; p=sys.argv[1]; compile(open(p,'rb').read(),p,'exec')\" ";
				return RunProcessSandboxed(pyExe, "-I -B -X utf8 " + mode + "\"" + filePath + "\"", Path.GetDirectoryName(filePath), 10000);
			}
			if (ext == ".cs")
			{
				string csText = "";
				try { csText = File.ReadAllText(filePath, Encoding.UTF8); } catch { }
				if (IsModernCSharpSyntax(csText))
				{
					return new SandboxRunResult { SkippedReason = "旧版编译器不支持 C# 6+ 语法", ExitCode = -1 };
				}
				string csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
				if (!File.Exists(csc))
				{
					return new SandboxRunResult { SkippedReason = "未找到 csc.exe", ExitCode = -1 };
				}
				string tmpDll = Path.Combine(Path.GetTempPath(), "aidesk_chk_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".dll");
				try
				{
					return RunProcessSandboxed(csc, "/nologo /t:library /out:\"" + tmpDll + "\" \"" + filePath + "\"", Path.GetDirectoryName(filePath), 12000);
				}
				finally
				{
					try { if (File.Exists(tmpDll)) File.Delete(tmpDll); } catch { }
				}
			}
			if (ext == ".json")
			{
				try
				{
					JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 67108864 };
					ser.DeserializeObject(File.ReadAllText(filePath, Encoding.UTF8));
					return new SandboxRunResult { Passed = true, ExitCode = 0, Stdout = "JSON 语法校验通过" };
				}
				catch (Exception ex)
				{
					return new SandboxRunResult { Passed = false, ExitCode = 1, Stderr = "JSON 语法错误：" + ex.Message };
				}
			}
			return new SandboxRunResult { SkippedReason = "暂不支持该文件类型", ExitCode = -1 };
		}

		public static SandboxRunResult RunSnippetInSandbox(string root, string language, string code)
		{
			string lang = (language ?? "python").Trim().ToLowerInvariant();
			if (lang == "py" || lang == "python")
			{
				string pyExe = FindBundledPython(root);
				if (string.IsNullOrEmpty(pyExe))
				{
					return new SandboxRunResult { Passed = false, ExitCode = 1, Stderr = "未找到内置 Python 运行时。" };
				}
				string tmpFile = Path.Combine(Path.GetTempPath(), "aidesk_run_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".py");
				try
				{
					File.WriteAllText(tmpFile, code ?? "", new UTF8Encoding(false));
					return RunProcessSandboxed(pyExe, "-I -B \"" + tmpFile + "\"", Path.GetTempPath(), 10000);
				}
				finally
				{
					try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
				}
			}
			return new SandboxRunResult { Passed = false, ExitCode = 1, Stderr = "当前沙箱内置一键运行暂支持 Python（.py），C# 请通过文件校验。" };
		}

		public static string FindBundledPython(string root)
		{
			if (!string.IsNullOrWhiteSpace(root))
			{
				string p1 = Path.Combine(root, @"runtime\mineru\python\python.exe");
				if (File.Exists(p1)) return p1;
				string p2 = Path.Combine(root, @"runtime\python\python.exe");
				if (File.Exists(p2)) return p2;
			}
			return null;
		}

		private static SandboxRunResult RunProcessSandboxed(string exePath, string arguments, string workDir, int timeoutMs)
		{
			SandboxRunResult res = new SandboxRunResult { CommandSummary = Path.GetFileName(exePath) + " " + arguments };
			StringBuilder stdout = new StringBuilder();
			StringBuilder stderr = new StringBuilder();
			using (ProcessJob job = new ProcessJob())
			using (Process proc = new Process())
			{
				proc.StartInfo = new ProcessStartInfo
				{
					FileName = exePath,
					Arguments = arguments,
					WorkingDirectory = string.IsNullOrEmpty(workDir) ? Path.GetTempPath() : workDir,
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					StandardOutputEncoding = Encoding.UTF8,
					StandardErrorEncoding = Encoding.UTF8
				};
				proc.StartInfo.EnvironmentVariables["PYTHONDONTWRITEBYTECODE"] = "1";
				proc.StartInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
				proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null && stdout.Length < 16000) stdout.AppendLine(e.Data); };
				proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null && stderr.Length < 16000) stderr.AppendLine(e.Data); };
				proc.Start();
				job.Assign(proc);
				proc.BeginOutputReadLine();
				proc.BeginErrorReadLine();
				if (!proc.WaitForExit(timeoutMs))
				{
					res.TimedOut = true;
					res.ExitCode = -1;
					res.Passed = false;
					try { proc.Kill(); } catch { }
					res.Stderr = "沙箱运行超时（超过 " + (timeoutMs / 1000) + " 秒，已自动终止防死循环）。";
					res.Stdout = stdout.ToString();
					return res;
				}
				proc.WaitForExit();
				res.ExitCode = proc.ExitCode;
				res.Passed = (proc.ExitCode == 0);
				res.Stdout = stdout.ToString();
				res.Stderr = stderr.ToString();
				return res;
			}
		}

		private static string FormatSandboxFailure(string filePath, SandboxRunResult res)
		{
			StringBuilder sb = new StringBuilder();
			sb.AppendFormat("文件 {0} 校验失败 (ExitCode={1})", Path.GetFileName(filePath), res.ExitCode);
			if (!string.IsNullOrWhiteSpace(res.Stderr)) sb.AppendLine().Append(res.Stderr.Trim());
			if (!string.IsNullOrWhiteSpace(res.Stdout)) sb.AppendLine().Append(res.Stdout.Trim());
			return Truncate(sb.ToString().Trim(), 1600);
		}

		private static string ResolveSafeCodePath(string workspaceDir, string filename)
		{
			string clean = (filename ?? "script.py").Trim().Replace('/', '\\').TrimStart('\\');
			if (Path.IsPathRooted(clean))
			{
				clean = Path.GetFileName(clean);
			}
			clean = clean.Replace("..", "_");
			return Path.Combine(workspaceDir, clean);
		}

		private static string GetStr(Dictionary<string, object> obj, string key)
		{
			object v;
			return (obj != null && obj.TryGetValue(key, out v) && v != null) ? Convert.ToString(v) : "";
		}

		private static bool GetBool(Dictionary<string, object> obj, string key, bool fallback)
		{
			object v;
			if (obj != null && obj.TryGetValue(key, out v) && v != null)
			{
				bool b;
				if (v is bool) return (bool)v;
				if (bool.TryParse(Convert.ToString(v), out b)) return b;
			}
			return fallback;
		}

		private static string Truncate(string s, int max)
		{
			if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
			return s.Substring(0, max) + "...";
		}
	}
}
