using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace AiDesk
{
	internal sealed class ToolExecutionResult
	{
		public string ToolName;
		public bool Success;
		public string Output;
		public string SummaryLine;
	}

	internal sealed class ToolBatchOutcome
	{
		public bool HasToolCalls;
		public string DisplayText;
		public string ObservationPrompt;
		public List<ToolExecutionResult> Results = new List<ToolExecutionResult>();
	}

	/// <summary>
	/// AiDesk 内置本地工具箱引擎（Tool Calling）：
	/// 支持 calc / datetime / list_dir / read_file / search_files / write_file / pdf_tool / web_fetch / run_shell。
	/// 零外部依赖，自带安全审批回调与 ProcessJob 超时保护。
	/// </summary>
	internal static class AgentToolbox
	{
		private static readonly HashSet<string> SafeReadOnlyCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"dir", "where", "whoami", "hostname", "ver", "ipconfig", "systeminfo", "tasklist", "date", "time", "echo", "chcp"
		};

		public static string ToolProtocolInstruction()
		{
			return "你可以使用以下本地工具获取精确结果或执行本机操作。需要调用工具时，直接输出一个严格合法的 <tool_call> JSON 块（禁止注释与多余逗号），系统会自动执行并把真实结果返回给你：\n" +
				"1) 高精度计算：<tool_call>{\"tool\":\"calc\",\"args\":{\"expr\":\"(125.5*4+sqrt(144))/2\"}}</tool_call>\n" +
				"2) 当前时间/日期计算：<tool_call>{\"tool\":\"datetime\",\"args\":{\"add_days\":0}}</tool_call>\n" +
				"3) 浏览本地目录：<tool_call>{\"tool\":\"list_dir\",\"args\":{\"path\":\"D:\\\\目录\"}}</tool_call>\n" +
				"4) 按行读取本地文件：<tool_call>{\"tool\":\"read_file\",\"args\":{\"path\":\"D:\\\\a.txt\",\"start_line\":1,\"end_line\":80}}</tool_call>\n" +
				"5) 搜索本地文件/内容：<tool_call>{\"tool\":\"search_files\",\"args\":{\"dir\":\"D:\\\\项目\",\"pattern\":\"*.py\",\"keyword\":\"def \"}}</tool_call>\n" +
				"6) 写入本地文件：<tool_call>{\"tool\":\"write_file\",\"args\":{\"path\":\"note.txt\",\"content\":\"正文\"}}</tool_call>\n" +
				"7) 离线 PDF 工具（info/merge/split/images_to_pdf）：<tool_call>{\"tool\":\"pdf_tool\",\"args\":{\"op\":\"info\",\"input\":\"D:\\\\a.pdf\"}}</tool_call>\n" +
				"8) 联网抓取网页正文：<tool_call>{\"tool\":\"web_fetch\",\"args\":{\"url\":\"https://example.com\"}}</tool_call>\n" +
				"9) 执行系统命令（非只读命令会自动弹窗请用户确认）：<tool_call>{\"tool\":\"run_shell\",\"args\":{\"command\":\"ipconfig\"}}</tool_call>\n" +
				"拿到工具返回的 [工具执行结果] 后，再结合结果向用户给出清晰准确的最终回答。";
		}

		public static string DescribeAvailableTools()
		{
			return "AiDesk 内置 9 大本地工具（对话中直接自然语言提问即可自动触发）：\r\n" +
				"1. calc — 高精度数学与科学函数计算器（sqrt/sin/cos/log/pow）\r\n" +
				"2. datetime — 获取当前精准时间、星期及日期加减间隔\r\n" +
				"3. list_dir — 浏览任意本地文件夹文件列表与大小\r\n" +
				"4. read_file — 按行号精准读取本地文本/代码/Office 文件\r\n" +
				"5. search_files — 按文件名与关键词极速检索本地目录\r\n" +
				"6. write_file — 安全新建或写入本地文件（自动留存撤销快照）\r\n" +
				"7. pdf_tool — 离线 PDF 页数查询、合并、按页拆分、图片转 PDF\r\n" +
				"8. web_fetch — 有网时抓取指定网页标题与纯文本正文\r\n" +
				"9. run_shell — 执行受限本机命令（只读自动执行，敏感命令需弹窗审批）";
		}

		public static ToolBatchOutcome ProcessToolCalls(string appRoot, string modelResponse, Func<string, bool> confirmShellCallback)
		{
			ToolBatchOutcome batch = new ToolBatchOutcome { DisplayText = modelResponse };
			if (string.IsNullOrWhiteSpace(modelResponse))
			{
				return batch;
			}
			MatchCollection matches = Regex.Matches(modelResponse, @"<tool_call>\s*(\{[\s\S]*?\})\s*</tool_call>", RegexOptions.IgnoreCase);
			if (matches.Count == 0)
			{
				return batch;
			}

			batch.HasToolCalls = true;
			JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 16777216 };
			string display = modelResponse;
			StringBuilder obs = new StringBuilder();
			obs.AppendLine("[工具执行结果（以下为本机真实执行输出，请据此继续回答或调用下一步工具）]");

			foreach (Match m in matches)
			{
				string json = m.Groups[1].Value;
				ToolExecutionResult res = ExecuteSingleToolJson(appRoot, json, ser, confirmShellCallback);
				batch.Results.Add(res);
				string icon = res.Success ? "🔧" : "⚠️";
				string badge = string.Format("\r\n\r\n{0} **工具 `{1}`**：{2}", icon, res.ToolName, res.SummaryLine);
				display = display.Replace(m.Value, badge);
				obs.AppendFormat("\r\n--- 工具: {0} ({1}) ---\r\n{2}\r\n", res.ToolName, res.Success ? "成功" : "失败", Truncate(res.Output, 3500));
			}

			batch.DisplayText = display.Trim();
			batch.ObservationPrompt = obs.ToString().Trim();
			return batch;
		}

		internal static ToolExecutionResult ExecuteSingleToolJson(string appRoot, string json, JavaScriptSerializer ser, Func<string, bool> confirmShellCallback)
		{
			ToolExecutionResult res = new ToolExecutionResult { ToolName = "unknown", Success = false };
			try
			{
				Dictionary<string, object> obj = ser.DeserializeObject(json) as Dictionary<string, object>;
				if (obj == null) throw new InvalidOperationException("tool_call JSON 格式无效。");
				string tool = GetStr(obj, "tool").Trim().ToLowerInvariant();
				if (string.IsNullOrEmpty(tool)) tool = GetStr(obj, "name").Trim().ToLowerInvariant();
				res.ToolName = string.IsNullOrEmpty(tool) ? "unknown" : tool;
				Dictionary<string, object> args = (obj.ContainsKey("args") ? obj["args"] as Dictionary<string, object> : null)
					?? (obj.ContainsKey("arguments") ? obj["arguments"] as Dictionary<string, object> : null)
					?? obj;

				switch (tool)
				{
					case "calc":
						string expr = GetStr(args, "expr");
						if (string.IsNullOrWhiteSpace(expr)) expr = GetStr(args, "expression");
						double val = SafeMathEvaluator.Evaluate(expr);
						string valStr = Math.Abs(val - Math.Round(val)) < 1e-11 ? Math.Round(val).ToString("0", CultureInfo.InvariantCulture) : val.ToString("G15", CultureInfo.InvariantCulture);
						res.Success = true;
						res.Output = expr + " = " + valStr;
						res.SummaryLine = "`" + expr + "` = **`" + valStr + "`**";
						break;

					case "datetime":
						int addDays = GetInt(args, "add_days", 0);
						DateTime now = DateTime.Now;
						DateTime target = now.AddDays(addDays);
						string[] weekdays = new string[] { "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六" };
						string info = string.Format("当前时间：{0:yyyy-MM-dd HH:mm:ss} ({1})", now, weekdays[(int)now.DayOfWeek]);
						if (addDays != 0)
						{
							info += string.Format("；偏移 {0} 天后：{1:yyyy-MM-dd} ({2})", addDays, target, weekdays[(int)target.DayOfWeek]);
						}
						string diffDateStr = GetStr(args, "diff_date");
						DateTime parsedDiff;
						if (!string.IsNullOrWhiteSpace(diffDateStr) && DateTime.TryParse(diffDateStr, out parsedDiff))
						{
							int days = (int)Math.Round((parsedDiff.Date - now.Date).TotalDays);
							info += string.Format("；距离 {0:yyyy-MM-dd} 相差 {1} 天", parsedDiff, days);
						}
						res.Success = true;
						res.Output = info;
						res.SummaryLine = info;
						break;

					case "list_dir":
						res = ExecuteListDir(args);
						break;

					case "read_file":
						res = ExecuteReadFile(args);
						break;

					case "search_files":
						res = ExecuteSearchFiles(args);
						break;

					case "write_file":
						res = ExecuteWriteFile(appRoot, args);
						break;

					case "pdf_tool":
						res = ExecutePdfTool(appRoot, args);
						break;

					case "web_fetch":
						res = ExecuteWebFetch(args);
						break;

					case "run_shell":
						res = ExecuteRunShell(args, confirmShellCallback);
						break;

					default:
						throw new InvalidOperationException("未知工具名称：" + tool);
				}
			}
			catch (Exception ex)
			{
				res.Success = false;
				res.Output = ex.Message;
				res.SummaryLine = ex.Message;
			}
			return res;
		}

		private static ToolExecutionResult ExecuteListDir(Dictionary<string, object> args)
		{
			string dir = GetStr(args, "path");
			if (string.IsNullOrWhiteSpace(dir)) dir = Environment.CurrentDirectory;
			if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("目录不存在：" + dir);

			StringBuilder sb = new StringBuilder();
			int count = 0;
			foreach (string d in Directory.GetDirectories(dir))
			{
				if (count >= 80) break;
				sb.AppendLine("[DIR]  " + Path.GetFileName(d));
				count++;
			}
			foreach (string f in Directory.GetFiles(dir))
			{
				if (count >= 80) break;
				FileInfo fi = new FileInfo(f);
				sb.AppendFormat("[FILE] {0} ({1:N1} KB, {2:yyyy-MM-dd HH:mm})\r\n", fi.Name, fi.Length / 1024.0, fi.LastWriteTime);
				count++;
			}
			string outStr = sb.Length > 0 ? sb.ToString().Trim() : "(空目录)";
			return new ToolExecutionResult
			{
				ToolName = "list_dir",
				Success = true,
				Output = outStr,
				SummaryLine = string.Format("列出 `{0}` 共 {1} 项", dir, count)
			};
		}

		private static ToolExecutionResult ExecuteReadFile(Dictionary<string, object> args)
		{
			string path = GetStr(args, "path");
			if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new FileNotFoundException("文件不存在：" + path);
			string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
			if (ext == ".docx")
			{
				string txt = OfficeSuite.ReadDocxIndexed(path) ?? "";
				return new ToolExecutionResult { ToolName = "read_file", Success = true, Output = Truncate(txt, 3500), SummaryLine = "已读取 Word `" + Path.GetFileName(path) + "`" };
			}
			if (ext == ".xlsx")
			{
				string txt = OfficeSuite.ReadXlsxAsMarkdown(path) ?? "";
				return new ToolExecutionResult { ToolName = "read_file", Success = true, Output = Truncate(txt, 3500), SummaryLine = "已读取 Excel `" + Path.GetFileName(path) + "`" };
			}
			if (ext == ".pptx")
			{
				string txt = OfficeSuite.ReadPptxAsMarkdown(path) ?? "";
				return new ToolExecutionResult { ToolName = "read_file", Success = true, Output = Truncate(txt, 3500), SummaryLine = "已读取 PPT `" + Path.GetFileName(path) + "`" };
			}
			string[] lines = File.ReadAllLines(path, Encoding.UTF8);
			int start = Math.Max(1, GetInt(args, "start_line", 1));
			int end = Math.Min(lines.Length, GetInt(args, "end_line", Math.Min(lines.Length, start + 99)));
			StringBuilder sb = new StringBuilder();
			for (int i = start; i <= end; i++)
			{
				sb.AppendFormat("{0,4} | {1}\r\n", i, lines[i - 1]);
			}
			return new ToolExecutionResult
			{
				ToolName = "read_file",
				Success = true,
				Output = sb.ToString().Trim(),
				SummaryLine = string.Format("读取 `{0}` 第 {1}~{2} 行（共 {3} 行）", Path.GetFileName(path), start, end, lines.Length)
			};
		}

		private static ToolExecutionResult ExecuteSearchFiles(Dictionary<string, object> args)
		{
			string dir = GetStr(args, "dir");
			if (string.IsNullOrWhiteSpace(dir)) dir = GetStr(args, "path");
			if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) throw new DirectoryNotFoundException("搜索目录不存在：" + dir);
			string pattern = GetStr(args, "pattern");
			if (string.IsNullOrWhiteSpace(pattern)) pattern = "*";
			string keyword = GetStr(args, "keyword");

			StringBuilder sb = new StringBuilder();
			int hits = 0;
			foreach (string file in Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories))
			{
				if (hits >= 40) break;
				if (file.IndexOf("\\.git\\", StringComparison.OrdinalIgnoreCase) >= 0 || file.IndexOf("\\node_modules\\", StringComparison.OrdinalIgnoreCase) >= 0 || file.IndexOf("\\__pycache__\\", StringComparison.OrdinalIgnoreCase) >= 0) continue;
				if (string.IsNullOrEmpty(keyword))
				{
					sb.AppendLine(file);
					hits++;
				}
				else
				{
					try
					{
						FileInfo fi = new FileInfo(file);
						if (fi.Length > 2 * 1024 * 1024) continue;
						string[] lines = File.ReadAllLines(file, Encoding.UTF8);
						for (int i = 0; i < lines.Length && hits < 40; i++)
						{
							if (lines[i].IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
							{
								sb.AppendFormat("{0}:{1}: {2}\r\n", file, i + 1, Truncate(lines[i].Trim(), 120));
								hits++;
							}
						}
					}
					catch { }
				}
			}
			string outStr = hits > 0 ? sb.ToString().Trim() : "未找到匹配项。";
			return new ToolExecutionResult
			{
				ToolName = "search_files",
				Success = true,
				Output = outStr,
				SummaryLine = string.Format("在 `{0}` 命中 {1} 条结果", dir, hits)
			};
		}

		private static ToolExecutionResult ExecuteWriteFile(string appRoot, Dictionary<string, object> args)
		{
			string rawPath = GetStr(args, "path");
			string content = GetStr(args, "content");
			if (string.IsNullOrWhiteSpace(rawPath)) rawPath = "output.txt";
			string outPath = Path.IsPathRooted(rawPath) ? rawPath : Path.Combine(appRoot, "data", "workspace", rawPath.TrimStart('\\', '/'));
			string dir = Path.GetDirectoryName(outPath);
			if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
			CodeAgent.SaveCodeSnapshot(appRoot, outPath);
			File.WriteAllText(outPath, content ?? "", new UTF8Encoding(false));
			return new ToolExecutionResult
			{
				ToolName = "write_file",
				Success = true,
				Output = "已写入文件：" + outPath + "（" + (content ?? "").Length + " 字符）",
				SummaryLine = "已写入 `" + outPath + "`"
			};
		}

		private static ToolExecutionResult ExecutePdfTool(string appRoot, Dictionary<string, object> args)
		{
			string pyExe = CodeAgent.FindBundledPython(appRoot);
			if (string.IsNullOrEmpty(pyExe)) throw new InvalidOperationException("未找到内置 Python 运行时，无法执行 PDF 工具。");
			string op = GetStr(args, "op").ToLowerInvariant();
			string exportDir = Path.Combine(appRoot, "data", "exports");
			Directory.CreateDirectory(exportDir);

			JavaScriptSerializer ser = new JavaScriptSerializer();
			string argsJson = ser.Serialize(args);
			string tmpPy = Path.Combine(Path.GetTempPath(), "aidesk_pdf_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".py");
			string pyCode = @"
import sys, os, json
args = json.loads(sys.argv[1])
export_dir = sys.argv[2]
op = str(args.get('op', 'info')).lower()
if op == 'info':
    inp = args.get('input', '')
    import pypdfium2 as pdfium
    doc = pdfium.PdfDocument(inp)
    print(f'PDF 文件: {os.path.basename(inp)} | 总页数: {len(doc)} 页 | 大小: {os.path.getsize(inp)/1024:.1f} KB')
elif op == 'images_to_pdf':
    from PIL import Image
    imgs = args.get('inputs', [])
    out = args.get('output') or os.path.join(export_dir, 'merged_images.pdf')
    if not os.path.isabs(out): out = os.path.join(export_dir, out)
    opened = [Image.open(p).convert('RGB') for p in imgs if os.path.exists(p)]
    if not opened: raise RuntimeError('没有找到有效的图片文件')
    opened[0].save(out, save_all=True, append_images=opened[1:])
    print(f'已将 {len(opened)} 张图片合成为 PDF: {out}')
elif op == 'merge':
    from pypdf import PdfWriter
    inputs = args.get('inputs', [])
    out = args.get('output') or os.path.join(export_dir, 'merged.pdf')
    if not os.path.isabs(out): out = os.path.join(export_dir, out)
    w = PdfWriter()
    for p in inputs:
        if os.path.exists(p): w.append(p)
    with open(out, 'wb') as f: w.write(f)
    print(f'已合并 {len(inputs)} 个 PDF 到: {out}')
elif op == 'split':
    from pypdf import PdfReader, PdfWriter
    inp = args.get('input', '')
    start_p = max(1, int(args.get('start_page', 1)))
    end_p = int(args.get('end_page', start_p))
    out = args.get('output') or os.path.join(export_dir, f'split_{start_p}_{end_p}.pdf')
    if not os.path.isabs(out): out = os.path.join(export_dir, out)
    r = PdfReader(inp)
    w = PdfWriter()
    for idx in range(start_p - 1, min(len(r.pages), end_p)):
        w.add_page(r.pages[idx])
    with open(out, 'wb') as f: w.write(f)
    print(f'已提取第 {start_p}-{end_p} 页到: {out}')
else:
    raise RuntimeError('不支持的 pdf_tool 操作: ' + op)
";
			try
			{
				File.WriteAllText(tmpPy, pyCode, new UTF8Encoding(false));
				using (ProcessJob job = new ProcessJob())
				using (Process p = new Process())
				{
					p.StartInfo = new ProcessStartInfo
					{
						FileName = pyExe,
						Arguments = "-I -B \"" + tmpPy + "\" \"" + argsJson.Replace("\"", "\\\"") + "\" \"" + exportDir + "\"",
						UseShellExecute = false,
						CreateNoWindow = true,
						RedirectStandardOutput = true,
						RedirectStandardError = true,
						StandardOutputEncoding = Encoding.UTF8,
						StandardErrorEncoding = Encoding.UTF8
					};
					p.StartInfo.EnvironmentVariables["PYTHONDONTWRITEBYTECODE"] = "1";
					p.StartInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
					p.Start();
					job.Assign(p);
					string stdout = p.StandardOutput.ReadToEnd();
					string stderr = p.StandardError.ReadToEnd();
					if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } throw new TimeoutException("PDF 工具执行超时。"); }
					if (p.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
					string outStr = stdout.Trim();
					return new ToolExecutionResult { ToolName = "pdf_tool", Success = true, Output = outStr, SummaryLine = outStr };
				}
			}
			finally
			{
				try { if (File.Exists(tmpPy)) File.Delete(tmpPy); } catch { }
			}
		}

		private static ToolExecutionResult ExecuteWebFetch(Dictionary<string, object> args)
		{
			string url = GetStr(args, "url").Trim();
			if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException("web_fetch 仅支持 http/https 网址。");
			}
			using (Process p = new Process())
			{
				p.StartInfo = new ProcessStartInfo
				{
					FileName = "curl.exe",
					Arguments = "-fsSL --connect-timeout 8 --max-time 15 -A \"Mozilla/5.0 AiDesk/2.2\" \"" + url + "\"",
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					StandardOutputEncoding = Encoding.UTF8
				};
				p.Start();
				string html = p.StandardOutput.ReadToEnd();
				if (!p.WaitForExit(16000) || p.ExitCode != 0 || string.IsNullOrWhiteSpace(html))
				{
					throw new InvalidOperationException("无法抓取网页（当前可能处于离线模式或目标网站拒绝访问）。");
				}
				string cleaned = Regex.Replace(html, @"<(script|style|noscript)[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
				cleaned = Regex.Replace(cleaned, @"<[^>]+>", " ");
				cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
				cleaned = Truncate(cleaned, 3600);
				return new ToolExecutionResult
				{
					ToolName = "web_fetch",
					Success = true,
					Output = cleaned,
					SummaryLine = string.Format("已抓取 `{0}`（提取 {1} 字）", url, cleaned.Length)
				};
			}
		}

		private static ToolExecutionResult ExecuteRunShell(Dictionary<string, object> args, Func<string, bool> confirmShellCallback)
		{
			string cmd = GetStr(args, "command").Trim();
			if (string.IsNullOrWhiteSpace(cmd)) throw new InvalidOperationException("run_shell 缺少 command 参数。");

			string firstToken = cmd.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];
			bool hasChain = cmd.IndexOf('&') >= 0 || cmd.IndexOf('|') >= 0 || cmd.IndexOf('>') >= 0 || cmd.IndexOf('<') >= 0 || cmd.IndexOf(';') >= 0;
			bool isSafeReadOnly = !hasChain && SafeReadOnlyCommands.Contains(firstToken);

			if (!isSafeReadOnly)
			{
				bool approved = (confirmShellCallback != null) && confirmShellCallback(cmd);
				if (!approved)
				{
					return new ToolExecutionResult
					{
						ToolName = "run_shell",
						Success = false,
						Output = "用户拒绝或未授权执行非只读系统命令：" + cmd,
						SummaryLine = "已拦截未授权命令 `" + Truncate(cmd, 60) + "`"
					};
				}
			}

			using (ProcessJob job = new ProcessJob())
			using (Process p = new Process())
			{
				p.StartInfo = new ProcessStartInfo
				{
					FileName = "cmd.exe",
					Arguments = "/c " + cmd,
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true
				};
				p.Start();
				job.Assign(p);
				string stdout = p.StandardOutput.ReadToEnd();
				string stderr = p.StandardError.ReadToEnd();
				if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } throw new TimeoutException("命令执行超过 10 秒已自动终止。"); }
				string combined = (stdout + "\r\n" + stderr).Trim();
				return new ToolExecutionResult
				{
					ToolName = "run_shell",
					Success = (p.ExitCode == 0),
					Output = string.IsNullOrWhiteSpace(combined) ? "(命令已执行，无输出)" : Truncate(combined, 3000),
					SummaryLine = string.Format("执行 `{0}` (ExitCode={1})", Truncate(cmd, 50), p.ExitCode)
				};
			}
		}

		private static string GetStr(Dictionary<string, object> obj, string key)
		{
			object v;
			return (obj != null && obj.TryGetValue(key, out v) && v != null) ? Convert.ToString(v) : "";
		}

		private static int GetInt(Dictionary<string, object> obj, string key, int fallback)
		{
			object v;
			if (obj != null && obj.TryGetValue(key, out v) && v != null)
			{
				int n;
				if (int.TryParse(Convert.ToString(v), out n)) return n;
			}
			return fallback;
		}

		private static string Truncate(string s, int max)
		{
			if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
			return s.Substring(0, max) + "...";
		}

		// =========================================================================
		// 零风险安全数学递归下降求值器（支持 + - * / ^ ( ) sqrt abs sin cos tan log ln pow min max pi e）
		// =========================================================================
		private sealed class SafeMathEvaluator
		{
			private readonly string text;
			private int pos;

			private SafeMathEvaluator(string expr)
			{
				text = (expr ?? "").Replace(" ", "").Replace("\t", "");
				pos = 0;
			}

			public static double Evaluate(string expr)
			{
				if (string.IsNullOrWhiteSpace(expr)) throw new InvalidOperationException("数学表达式为空。");
				SafeMathEvaluator ev = new SafeMathEvaluator(expr);
				double val = ev.ParseExpression();
				if (ev.pos < ev.text.Length) throw new InvalidOperationException("表达式存在无法解析的字符：" + ev.text.Substring(ev.pos));
				return val;
			}

			private double ParseExpression()
			{
				double x = ParseTerm();
				while (pos < text.Length)
				{
					if (text[pos] == '+') { pos++; x += ParseTerm(); }
					else if (text[pos] == '-') { pos++; x -= ParseTerm(); }
					else break;
				}
				return x;
			}

			private double ParseTerm()
			{
				double x = ParsePower();
				while (pos < text.Length)
				{
					if (text[pos] == '*') { pos++; x *= ParsePower(); }
					else if (text[pos] == '/')
					{
						pos++;
						double d = ParsePower();
						if (Math.Abs(d) < 1e-15) throw new DivideByZeroException("除数不能为 0。");
						x /= d;
					}
					else if (text[pos] == '%') { pos++; x %= ParsePower(); }
					else break;
				}
				return x;
			}

			private double ParsePower()
			{
				double x = ParseUnary();
				if (pos < text.Length && text[pos] == '^')
				{
					pos++;
					x = Math.Pow(x, ParsePower());
				}
				return x;
			}

			private double ParseUnary()
			{
				if (pos < text.Length && text[pos] == '+') { pos++; return ParseUnary(); }
				if (pos < text.Length && text[pos] == '-') { pos++; return -ParseUnary(); }
				return ParsePrimary();
			}

			private double ParsePrimary()
			{
				if (pos >= text.Length) throw new InvalidOperationException("表达式不完整。");
				if (text[pos] == '(')
				{
					pos++;
					double v = ParseExpression();
					if (pos >= text.Length || text[pos] != ')') throw new InvalidOperationException("缺少右括号。");
					pos++;
					return v;
				}
				if (char.IsLetter(text[pos]))
				{
					int start = pos;
					while (pos < text.Length && char.IsLetterOrDigit(text[pos])) pos++;
					string name = text.Substring(start, pos - start).ToLowerInvariant();
					if (name == "pi") return Math.PI;
					if (name == "e") return Math.E;
					if (pos >= text.Length || text[pos] != '(') throw new InvalidOperationException("未知标识符：" + name);
					pos++;
					List<double> fnArgs = new List<double>();
					fnArgs.Add(ParseExpression());
					while (pos < text.Length && text[pos] == ',') { pos++; fnArgs.Add(ParseExpression()); }
					if (pos >= text.Length || text[pos] != ')') throw new InvalidOperationException("函数缺少右括号：" + name);
					pos++;
					switch (name)
					{
						case "sqrt": return Math.Sqrt(fnArgs[0]);
						case "abs": return Math.Abs(fnArgs[0]);
						case "sin": return Math.Sin(fnArgs[0]);
						case "cos": return Math.Cos(fnArgs[0]);
						case "tan": return Math.Tan(fnArgs[0]);
						case "log": return fnArgs.Count > 1 ? Math.Log(fnArgs[0], fnArgs[1]) : Math.Log10(fnArgs[0]);
						case "ln": return Math.Log(fnArgs[0]);
						case "round": return Math.Round(fnArgs[0]);
						case "pow": return Math.Pow(fnArgs[0], fnArgs.Count > 1 ? fnArgs[1] : 2.0);
						case "min": return fnArgs.Count > 1 ? Math.Min(fnArgs[0], fnArgs[1]) : fnArgs[0];
						case "max": return fnArgs.Count > 1 ? Math.Max(fnArgs[0], fnArgs[1]) : fnArgs[0];
						default: throw new InvalidOperationException("不支持的数学函数：" + name);
					}
				}
				int numStart = pos;
				while (pos < text.Length && (char.IsDigit(text[pos]) || text[pos] == '.')) pos++;
				double num;
				if (!double.TryParse(text.Substring(numStart, pos - numStart), NumberStyles.Float, CultureInfo.InvariantCulture, out num))
				{
					throw new InvalidOperationException("无效数字：" + text.Substring(numStart));
				}
				return num;
			}
		}
	}
}
