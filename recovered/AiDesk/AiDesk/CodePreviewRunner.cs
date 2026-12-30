using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AiDesk
{
	internal enum PreviewLanguage
	{
		Unknown,
		Python,
		CSharp,
		Java,
		Html,
		Cpp,
		C
	}

	internal enum PreviewRenderKind
	{
		Console,
		Gui,
		Web,
		Chart
	}

	internal enum PreviewEndReason
	{
		Completed,
		CompileError,
		RuntimeError,
		MissingEnvironment,
		UserCancelled,
		TimedOut,
		OutputLimitExceeded,
		GuardNotReady,
		PolicyBlocked,
		UnsupportedLanguage
	}

	internal enum PreviewInputMode
	{
		None,
		PresetThenEof,
		InteractiveLine
	}

	internal enum PreviewCapabilityLevel
	{
		Missing,
		Detected,
		Verified
	}

	internal sealed class PreviewCapability
	{
		public PreviewLanguage Language;
		public PreviewRenderKind RenderKind;
		public PreviewCapabilityLevel Level;
		public bool CanRun;
		public string ToolSource;
		public string ToolPath;
		public string VersionInfo;
		public string MissingRequirement;
		public string StatusSummary;
	}

	internal sealed class PreviewFixRequest
	{
		public string SourceConversationId;
		public long FailedRunId;
		public string Language;
		public string FailedCode;
		public string ErrorExcerpt;
		public string Summary;
		public bool CodeModifiedAfterFail;
		public bool IsAdjustment;
		public string AdjustmentInstruction;
		public string EnvironmentSummary;
		public string DiagnosticHint;
	}

	internal sealed class CodePreviewRequest
	{
		public long RunId;
		public string RawLanguage;
		public PreviewLanguage ExplicitLanguage = PreviewLanguage.Unknown;
		public string Code;
		public PreviewInputMode InputMode = PreviewInputMode.None;
		public bool InputModeExplicit;
		public string StdinText;
		public int CompileTimeoutMs = 20000;
		public int ConsoleTimeoutMs = 15000;
		public int InteractiveTimeoutMs = 300000;
		public bool PolicyAllowsRun = true;
		public bool UserRequestedRun = true;
		public bool RequireProcessGuard;
		public Func<Process, ProcessJob, ComputeProfile, ProcessGuardReport> ProcessGuardHook;
	}

	internal sealed class CodePreviewResult
	{
		public long RunId;
		public PreviewLanguage Language;
		public PreviewRenderKind RenderKind;
		public PreviewEndReason EndReason;
		public bool Success;
		public bool TimedOut;
		public bool OutputTruncated;
		public bool Cancelled;
		public int ExitCode;
		public long CompileElapsedMs;
		public long ElapsedMs;
		public string ToolSource;
		public string Summary;
		public string Stdout;
		public string Stderr;
		public string HtmlFilePath;
		public int InjectedHeaderLines;
		public int SkippedImageCount;
		public string ImageSkipReason;
		public ProcessGuardReport GuardReport;
		public bool PendingCleanup;
		public string PendingCleanupDir;
		public List<string> ImagePaths = new List<string>();
		public List<ErrorLocation> ErrorLocations = new List<ErrorLocation>();
	}

	/// <summary>
	/// 独立、按实例管理生命周期的多语言代码预览运行器（v4.4.0）：
	/// - 明确区分“查看源码”与“授权运行”，提供 CanStartPreview 门控与 ProbeCapability 工具链探测；
	/// - 每次运行分配独立 RunId 与独立临时子目录，精确区分编译失败、运行失败、超时、输出超限与保护未就绪；
	/// - 统一按 UTF-8 字节计数（双流合计 262,144 字节）并在字符边界安全截断；
	/// - 显式支持 无需输入 / 预置后结束(EOF) / 逐行交互 三种输入模式，写入不阻塞停止流程。
	/// </summary>
	internal sealed class CodePreviewRunner : IDisposable
	{
		internal const int MaxOutputBytes = 256 * 1024;
		internal const int MaxPreviewImages = 12;
		internal const long MaxPreviewImagesTotalBytes = 32L * 1024L * 1024L;
		private static long nextRunIdSeed;

		private readonly string appRoot;
		private readonly object runLock = new object();
		private readonly string sandboxDir;
		private readonly List<string> ownedRunDirs = new List<string>();
		private readonly Dictionary<string, PreviewCapability> capabilityCache = new Dictionary<string, PreviewCapability>(StringComparer.OrdinalIgnoreCase);
		private ProcessJob activeJob;
		private Process activeProcess;
		private StreamWriter activeStdin;
		private bool activeStdinClosed;
		private long activeRunId;
		private bool disposed;

		public CodePreviewRunner(string appRoot)
		{
			this.appRoot = appRoot ?? "";
			sandboxDir = Path.Combine(Path.GetTempPath(), "AiDeskPreview_" + Guid.NewGuid().ToString("N").Substring(0, 10));
		}

		public string SandboxDir
		{
			get { return sandboxDir; }
		}

		public bool HasPendingCleanup
		{
			get
			{
				lock (runLock)
				{
					for (int i = 0; i < ownedRunDirs.Count; i++)
					{
						if (Directory.Exists(ownedRunDirs[i])) return true;
					}
					return Directory.Exists(sandboxDir);
				}
			}
		}

		public static long AllocateRunId()
		{
			return Interlocked.Increment(ref nextRunIdSeed);
		}

		internal static bool CanStartPreview(bool policyAllowsRun, bool userRequestedRun, bool toolReady, bool alreadyRunning)
		{
			return policyAllowsRun && userRequestedRun && toolReady && !alreadyRunning;
		}

		public static bool IsPreviewSupported(string fenceLanguage, string code)
		{
			return NormalizeLanguage(fenceLanguage, code) != PreviewLanguage.Unknown;
		}

		/// <summary>
		/// 仅按显式代码块标签解析语言（css / js 等独立片段返回 Unknown，避免误判为可直接执行的独立网页）。
		/// </summary>
		public static PreviewLanguage ResolveExplicitLanguage(string fenceLanguage)
		{
			string l = (fenceLanguage ?? "").Trim().ToLowerInvariant();
			if (l == "python" || l == "py" || l == "python3") return PreviewLanguage.Python;
			if (l == "csharp" || l == "cs" || l == "c#" || l == "dotnet") return PreviewLanguage.CSharp;
			if (l == "java") return PreviewLanguage.Java;
			if (l == "html" || l == "htm" || l == "svg" || l == "xhtml") return PreviewLanguage.Html;
			if (l == "cpp" || l == "c++" || l == "cxx" || l == "cc") return PreviewLanguage.Cpp;
			if (l == "c") return PreviewLanguage.C;
			return PreviewLanguage.Unknown;
		}

		public static PreviewLanguage NormalizeLanguage(string fenceLanguage, string code)
		{
			string l = (fenceLanguage ?? "").Trim().ToLowerInvariant();
			// 独立 CSS/JS/JSON/XML/Markdown 等非可执行标签不强行推断
			if (l == "css" || l == "js" || l == "javascript" || l == "ts" || l == "typescript" ||
				l == "json" || l == "xml" || l == "yaml" || l == "yml" || l == "md" || l == "markdown" ||
				l == "text" || l == "txt" || l == "sql" || l == "bash" || l == "sh" || l == "cmd" || l == "powershell")
			{
				return PreviewLanguage.Unknown;
			}
			PreviewLanguage explicitLang = ResolveExplicitLanguage(l);
			if (explicitLang != PreviewLanguage.Unknown)
			{
				return explicitLang;
			}

			// 未标注语言时根据源码特征做保守推荐
			string src = code ?? "";
			if (Regex.IsMatch(src, @"<!DOCTYPE\s+html|<html\b|<svg\b", RegexOptions.IgnoreCase)) return PreviewLanguage.Html;
			if (src.IndexOf("public static void main", StringComparison.Ordinal) >= 0 && src.IndexOf("System.out", StringComparison.Ordinal) >= 0) return PreviewLanguage.Java;
			if (src.IndexOf("using System;", StringComparison.Ordinal) >= 0 && src.IndexOf("class ", StringComparison.Ordinal) >= 0) return PreviewLanguage.CSharp;
			if (Regex.IsMatch(src, @"(?m)^\s*(?:def\s+\w+\(|import\s+\w+|from\s+\w+\s+import\s+|print\()")) return PreviewLanguage.Python;
			return PreviewLanguage.Unknown;
		}

		public static string GetLanguageDisplayName(PreviewLanguage lang, PreviewRenderKind kind)
		{
			string baseName;
			switch (lang)
			{
				case PreviewLanguage.Python: baseName = "Python"; break;
				case PreviewLanguage.CSharp: baseName = "C#"; break;
				case PreviewLanguage.Java: baseName = "Java"; break;
				case PreviewLanguage.Html: baseName = "HTML/SVG"; break;
				case PreviewLanguage.Cpp: baseName = "C++"; break;
				case PreviewLanguage.C: baseName = "C"; break;
				default: baseName = "仅查看源码"; break;
			}
			if (lang == PreviewLanguage.Unknown)
			{
				return baseName;
			}
			switch (kind)
			{
				case PreviewRenderKind.Gui: return baseName + " · 桌面窗口";
				case PreviewRenderKind.Chart: return baseName + " · 图表预览";
				case PreviewRenderKind.Web: return baseName + " · 网页兼容预览";
				default: return baseName + " · 控制台";
			}
		}

		public static PreviewRenderKind DetectRenderKind(PreviewLanguage lang, string code)
		{
			string s = code ?? "";
			if (lang == PreviewLanguage.Html)
			{
				return PreviewRenderKind.Web;
			}
			if (lang == PreviewLanguage.Python)
			{
				if (Regex.IsMatch(s, @"\b(tkinter|PyQt5|PyQt6|PySide2|PySide6|wx|pygame|turtle)\b"))
				{
					return PreviewRenderKind.Gui;
				}
				if (Regex.IsMatch(s, @"\b(matplotlib|pyplot|seaborn|pylab)\b"))
				{
					return PreviewRenderKind.Chart;
				}
				return PreviewRenderKind.Console;
			}
			if (lang == PreviewLanguage.CSharp)
			{
				if (s.IndexOf("System.Windows.Forms", StringComparison.Ordinal) >= 0 ||
					s.IndexOf("Application.Run", StringComparison.Ordinal) >= 0 ||
					s.IndexOf(": Form", StringComparison.Ordinal) >= 0)
				{
					return PreviewRenderKind.Gui;
				}
				return PreviewRenderKind.Console;
			}
			if (lang == PreviewLanguage.Java)
			{
				if (s.IndexOf("javax.swing", StringComparison.Ordinal) >= 0 ||
					s.IndexOf("java.awt", StringComparison.Ordinal) >= 0 ||
					s.IndexOf("JFrame", StringComparison.Ordinal) >= 0)
				{
					return PreviewRenderKind.Gui;
				}
				return PreviewRenderKind.Console;
			}
			return PreviewRenderKind.Console;
		}

		public static PreviewInputMode RecommendInputMode(PreviewLanguage lang, PreviewRenderKind kind, string code)
		{
			if (lang == PreviewLanguage.Unknown || lang == PreviewLanguage.Html || kind == PreviewRenderKind.Gui)
			{
				return PreviewInputMode.None;
			}
			return IsInteractiveConsoleCode(lang, code) ? PreviewInputMode.InteractiveLine : PreviewInputMode.None;
		}

		/// <summary>
		/// 静态扫描明显高危系统/删除/外部进程调用语句，作为补充风险提示（不替代运行权限控制）。
		/// </summary>
		public static List<string> FindRiskyPatterns(string code)
		{
			List<string> hits = new List<string>();
			if (string.IsNullOrWhiteSpace(code)) return hits;
			KeyValuePair<string, string>[] rules = new KeyValuePair<string, string>[]
			{
				new KeyValuePair<string, string>(@"shutil\.rmtree\s*\(", "递归删除目录 (shutil.rmtree)"),
				new KeyValuePair<string, string>(@"os\.(?:remove|unlink|rmdir|removedirs)\s*\(", "删除文件/目录 (os.remove/rmdir)"),
				new KeyValuePair<string, string>(@"(?:File|Directory)\.Delete\s*\(", "删除文件/目录 (File/Directory.Delete)"),
				new KeyValuePair<string, string>(@"Process\.Start\s*\(", "启动外部进程 (Process.Start)"),
				new KeyValuePair<string, string>(@"os\.system\s*\(|subprocess\.(?:Popen|run|call)\s*\(", "执行系统命令 (os.system/subprocess)"),
				new KeyValuePair<string, string>(@"Runtime\.getRuntime\s*\(\s*\)\.exec\s*\(|ProcessBuilder\b", "执行系统命令 (Runtime.exec/ProcessBuilder)"),
				new KeyValuePair<string, string>(@"\b(?:format|del|rmdir|rd|reg\s+delete|shutdown)\b", "潜在破坏性系统指令 (format/del/reg/shutdown)")
			};
			for (int i = 0; i < rules.Length; i++)
			{
				if (Regex.IsMatch(code, rules[i].Key, RegexOptions.IgnoreCase))
				{
					hits.Add(rules[i].Value);
				}
			}
			return hits;
		}

		public static string ExtractJavaPublicClassName(string code)
		{
			if (!string.IsNullOrWhiteSpace(code))
			{
				Match m = Regex.Match(code, @"\bpublic\s+(?:final\s+|abstract\s+)?class\s+([A-Za-z_][A-Za-z0-9_]*)\b");
				if (m.Success) return m.Groups[1].Value;

				// 若无 public class 但有多个 class，优先选择包含 main 方法的类
				Match mainMatch = Regex.Match(code, @"\bpublic\s+static\s+void\s+main\s*\(", RegexOptions.Multiline);
				if (mainMatch.Success)
				{
					string prefix = code.Substring(0, mainMatch.Index);
					MatchCollection allBefore = Regex.Matches(prefix, @"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)\b");
					if (allBefore.Count > 0)
					{
						return allBefore[allBefore.Count - 1].Groups[1].Value;
					}
				}

				Match m2 = Regex.Match(code, @"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)\b");
				if (m2.Success) return m2.Groups[1].Value;
			}
			return "Main";
		}

		internal static string ExtractJavaPackageName(string code)
		{
			if (string.IsNullOrWhiteSpace(code)) return "";
			Match m = Regex.Match(code, @"(?m)^\s*package\s+([A-Za-z_][A-Za-z0-9_\.]*)\s*;");
			return m.Success ? m.Groups[1].Value.Trim() : "";
		}

		public static string BuildHtmlPreviewDocument(string code, bool isSvg)
		{
			string s = (code ?? "").Trim();
			if (isSvg || (s.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) && s.IndexOf("<html", StringComparison.OrdinalIgnoreCase) < 0))
			{
				return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\">" +
					"<style>body{margin:16px;background:#fff;display:flex;justify-content:center;align-items:center;font-family:'Microsoft YaHei UI',sans-serif;}</style>" +
					"</head><body>" + s + "</body></html>";
			}
			if (s.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				if (s.IndexOf("X-UA-Compatible", StringComparison.OrdinalIgnoreCase) < 0)
				{
					int headIdx = s.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
					if (headIdx >= 0)
					{
						return s.Insert(headIdx + 6, "<meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\">");
					}
				}
				return s;
			}
			return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\">" +
				"<style>body{margin:16px;font-family:'Microsoft YaHei UI',sans-serif;color:#1f2937;}</style>" +
				"</head><body>" + s + "</body></html>";
		}

		public static bool IsInteractiveConsoleCode(PreviewLanguage lang, string code)
		{
			string s = code ?? "";
			if (lang == PreviewLanguage.CSharp)
			{
				return s.IndexOf("Console.ReadLine", StringComparison.Ordinal) >= 0 ||
					s.IndexOf("Console.Read(", StringComparison.Ordinal) >= 0 ||
					s.IndexOf("Console.ReadKey", StringComparison.Ordinal) >= 0;
			}
			if (lang == PreviewLanguage.Python)
			{
				return Regex.IsMatch(s, @"\binput\s*\(|sys\.stdin");
			}
			if (lang == PreviewLanguage.Java)
			{
				return s.IndexOf("Scanner", StringComparison.Ordinal) >= 0 ||
					s.IndexOf("System.in", StringComparison.Ordinal) >= 0 ||
					s.IndexOf("BufferedReader", StringComparison.Ordinal) >= 0;
			}
			if (lang == PreviewLanguage.C || lang == PreviewLanguage.Cpp)
			{
				return Regex.IsMatch(s, @"\b(scanf|gets|fgets|getline|cin)\b");
			}
			return false;
		}

		/// <summary>
		/// 构建用于发送给 AI 诊断的错误摘要：短错误完整保留；超长错误保留开头上下文 + 末尾根因并脱敏本地用户路径。
		/// </summary>
		internal static string BuildErrorExcerpt(string stderr, string summary, int maxChars)
		{
			int limit = Math.Max(200, maxChars);
			string raw = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : (summary ?? "").Trim();
			if (string.IsNullOrEmpty(raw))
			{
				return "(无详细错误输出)";
			}
			raw = RedactUserPaths(raw);
			if (raw.Length <= limit)
			{
				return raw;
			}
			string marker = "\r\n...(中间已省略，已保留开头上下文与末尾报错根因)...\r\n";
			int remain = Math.Max(40, limit - marker.Length);
			int headLen = Math.Max(20, (int)(remain * 0.4));
			int tailLen = Math.Max(20, remain - headLen);
			return raw.Substring(0, headLen).TrimEnd() + marker + raw.Substring(raw.Length - tailLen).TrimStart();
		}

		private static string RedactUserPaths(string text)
		{
			if (string.IsNullOrEmpty(text)) return "";
			string s = Regex.Replace(text, @"[A-Za-z]:\\Users\\[^\\\r\n""']+", @"<USER>", RegexOptions.IgnoreCase);
			return s;
		}

		/// <summary>
		/// 生成当前预览运行器的简明离线环境画像，供 AI 准确判断是语法错误还是离线沙箱依赖限制。
		/// </summary>
		internal static string BuildEnvironmentSummary(PreviewLanguage lang, string toolSource)
		{
			string src = string.IsNullOrWhiteSpace(toolSource) ? "" : ("（" + toolSource.Trim() + "）");
			switch (lang)
			{
			case PreviewLanguage.CSharp:
				return "C# 离线单文件沙箱" + src + "，仅包含 .NET 内置基础库，无法在线还原 NuGet 第三方包，也无本机外部数据库服务。";
			case PreviewLanguage.Python:
				return "Python 离线单文件沙箱" + src + "，仅可使用已安装的本地库，无法在线 pip install 第三方包。";
			case PreviewLanguage.Java:
				return "Java 离线单文件沙箱" + src + "，仅包含 JDK 标准库，无第三方 Maven/Gradle 依赖 jar。";
			case PreviewLanguage.C:
			case PreviewLanguage.Cpp:
				return "C/C++ 离线单文件沙箱" + src + "，仅包含标准库头文件，无额外第三方静态/动态库。";
			case PreviewLanguage.Html:
				return "本地离线 WebBrowser 预览沙箱，无法访问外网 CDN 资源。";
			default:
				return "本地离线代码预览沙箱" + src + "，无外网依赖下载能力。";
			}
		}

		/// <summary>
		/// 针对常见环境/缺包报错生成确定性预判提示，避免小模型误判或原样复读会再次报错的代码。
		/// </summary>
		internal static string BuildDeterministicDiagnosticHint(PreviewLanguage lang, string errorExcerpt)
		{
			string err = errorExcerpt ?? "";
			if (string.IsNullOrWhiteSpace(err))
			{
				return "";
			}
			if (lang == PreviewLanguage.CSharp)
			{
				if (err.IndexOf("CS1069", StringComparison.OrdinalIgnoreCase) >= 0 ||
					err.IndexOf("System.Data.SqlClient", StringComparison.OrdinalIgnoreCase) >= 0 ||
					err.IndexOf("Microsoft.Data.SqlClient", StringComparison.OrdinalIgnoreCase) >= 0 ||
					err.IndexOf("MySql.Data", StringComparison.OrdinalIgnoreCase) >= 0 ||
					err.IndexOf("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return "检测到缺少外部 NuGet 程序集（如 CS1069 类型已转发到独立包）。这不是语法错误，而是当前 .NET 离线沙箱未引用第三方 NuGet 包；真实项目需执行 dotnet add package 安装对应包，在离线沙箱演示请改用纯内置集合/内存模拟或 System.Text.Json。";
				}
				if (err.IndexOf("CS0246", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return "CS0246 表示未找到类型或命名空间，请核对是否缺少 using 指令、拼写错误，或引用了当前离线沙箱未安装的外部 NuGet 包。";
				}
			}
			else if (lang == PreviewLanguage.Python)
			{
				if (err.IndexOf("ModuleNotFoundError", StringComparison.OrdinalIgnoreCase) >= 0 ||
					err.IndexOf("No module named", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return "检测到缺少 Python 第三方模块（ModuleNotFoundError）。当前离线沙箱无法在线 pip install，请说明真实环境安装命令，并给出仅使用 Python 标准库的离线替代代码。";
				}
			}
			else if (lang == PreviewLanguage.Java)
			{
				if (err.IndexOf("package ", StringComparison.OrdinalIgnoreCase) >= 0 && err.IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return "检测到缺少第三方 Java 依赖包（package does not exist）。当前离线沙箱仅含 JDK 标准库，请说明 Maven/Gradle 依赖配置，并给出纯 JDK 替代实现。";
				}
			}
			return "";
		}

		/// <summary>
		/// 将 Python 图表前置注入代码偏移后的行号映射回用户原始代码行号。
		/// </summary>
		internal static string RemapInjectedPythonLineNumbers(string stderr, int injectedLines)
		{
			if (string.IsNullOrWhiteSpace(stderr) || injectedLines <= 0)
			{
				return stderr ?? "";
			}
			return Regex.Replace(
				stderr,
				@"(File\s+""[^""]*preview_main\.py"",\s*line\s+)(\d+)",
				delegate(Match m)
				{
					int reported;
					if (int.TryParse(m.Groups[2].Value, out reported))
					{
						if (reported > injectedLines)
						{
							return m.Groups[1].Value + (reported - injectedLines).ToString();
						}
						return m.Groups[1].Value + reported.ToString() + " [图表捕获包装内部]";
					}
					return m.Value;
				},
				RegexOptions.IgnoreCase);
		}

		/// <summary>
		/// 自然数字排序（确保 chart_2.png 排在 chart_10.png 之前）。
		/// </summary>
		internal static int CompareNaturalFileName(string pathA, string pathB)
		{
			string a = Path.GetFileName(pathA ?? "") ?? "";
			string b = Path.GetFileName(pathB ?? "") ?? "";
			int ia = 0;
			int ib = 0;
			while (ia < a.Length && ib < b.Length)
			{
				if (char.IsDigit(a[ia]) && char.IsDigit(b[ib]))
				{
					int sa = ia;
					while (ia < a.Length && char.IsDigit(a[ia])) ia++;
					int sb = ib;
					while (ib < b.Length && char.IsDigit(b[ib])) ib++;
					string na = a.Substring(sa, ia - sa).TrimStart('0');
					string nb = b.Substring(sb, ib - sb).TrimStart('0');
					if (na.Length != nb.Length) return na.Length.CompareTo(nb.Length);
					int numCmp = string.CompareOrdinal(na, nb);
					if (numCmp != 0) return numCmp;
					if ((ia - sa) != (ib - sb)) return (ia - sa).CompareTo(ib - sb);
				}
				else
				{
					char ca = char.ToLowerInvariant(a[ia]);
					char cb = char.ToLowerInvariant(b[ib]);
					if (ca != cb) return ca.CompareTo(cb);
					ia++;
					ib++;
				}
			}
			return (a.Length - ia).CompareTo(b.Length - ib);
		}

		/// <summary>
		/// 在不超出 UTF-8 剩余字节额度的前提下，按完整 Unicode 字符（含代理对）截取最大前缀。
		/// </summary>
		internal static string SliceUtf8Prefix(string text, int maxUtf8Bytes, out int usedBytes, out bool truncated)
		{
			usedBytes = 0;
			truncated = false;
			if (string.IsNullOrEmpty(text))
			{
				return "";
			}
			if (maxUtf8Bytes <= 0)
			{
				truncated = true;
				return "";
			}
			int totalBytes = Encoding.UTF8.GetByteCount(text);
			if (totalBytes <= maxUtf8Bytes)
			{
				usedBytes = totalBytes;
				return text;
			}
			truncated = true;
			char[] chars = text.ToCharArray();
			int i = 0;
			int acc = 0;
			while (i < chars.Length)
			{
				int charLen = 1;
				if (char.IsHighSurrogate(chars[i]) && i + 1 < chars.Length && char.IsLowSurrogate(chars[i + 1]))
				{
					charLen = 2;
				}
				int stepBytes = Encoding.UTF8.GetByteCount(chars, i, charLen);
				if (acc + stepBytes > maxUtf8Bytes)
				{
					break;
				}
				acc += stepBytes;
				i += charLen;
			}
			usedBytes = acc;
			return i > 0 ? text.Substring(0, i) : "";
		}

		public void InvalidateCapabilityCache()
		{
			lock (capabilityCache)
			{
				capabilityCache.Clear();
			}
		}

		/// <summary>
		/// 按需探测本机工具链可用性（不执行任何用户代码，结果仅在当前预览实例会话内缓存）。
		/// </summary>
		internal PreviewCapability ProbeCapability(PreviewLanguage language, PreviewRenderKind kind)
		{
			string cacheKey = language.ToString() + ":" + kind.ToString();
			lock (capabilityCache)
			{
				PreviewCapability cached;
				if (capabilityCache.TryGetValue(cacheKey, out cached))
				{
					return cached;
				}
			}

			PreviewCapability cap = ProbeCapabilityUncached(language, kind);
			lock (capabilityCache)
			{
				capabilityCache[cacheKey] = cap;
			}
			return cap;
		}

		private PreviewCapability ProbeCapabilityUncached(PreviewLanguage language, PreviewRenderKind kind)
		{
			PreviewCapability cap = new PreviewCapability
			{
				Language = language,
				RenderKind = kind,
				Level = PreviewCapabilityLevel.Missing,
				CanRun = false
			};

			if (language == PreviewLanguage.Unknown)
			{
				cap.MissingRequirement = "未识别为可运行语言（可手动切换语言后重试）";
				cap.StatusSummary = "仅查看源码 · 未指定可运行语言";
				return cap;
			}

			if (language == PreviewLanguage.Html)
			{
				cap.Level = PreviewCapabilityLevel.Detected;
				cap.CanRun = true;
				cap.ToolSource = "内置兼容网页控件";
				cap.StatusSummary = "可预览 · 内置兼容网页控件";
				return cap;
			}

			if (language == PreviewLanguage.Python)
			{
				string bundled = CodeAgent.FindBundledPython(appRoot);
				string pyExe = bundled;
				string source = "内置 Python";
				if (string.IsNullOrEmpty(pyExe))
				{
					pyExe = FindExecutableInPath("python.exe");
					source = "系统 PATH Python";
				}
				if (string.IsNullOrEmpty(pyExe))
				{
					cap.MissingRequirement = "未找到内置 runtime\\mineru\\python\\python.exe 或系统 PATH 中的 python.exe";
					cap.StatusSummary = "缺少 Python 解释器";
					return cap;
				}
				cap.Level = PreviewCapabilityLevel.Detected;
				cap.CanRun = true;
				cap.ToolSource = source;
				cap.ToolPath = pyExe;
				cap.StatusSummary = (kind == PreviewRenderKind.Chart)
					? ("可运行 · " + source + "（图表依赖本机绘图库）")
					: ("可运行 · " + source);
				return cap;
			}

			if (language == PreviewLanguage.CSharp)
			{
				string csc = LocateFrameworkCsc();
				string dotnet = FindExecutableInPath("dotnet.exe");
				if (!string.IsNullOrEmpty(csc))
				{
					cap.Level = PreviewCapabilityLevel.Detected;
					cap.CanRun = true;
					cap.ToolSource = "系统 .NET Framework csc";
					cap.ToolPath = csc;
					cap.StatusSummary = !string.IsNullOrEmpty(dotnet)
						? "可运行 · 系统 csc（支持 .NET SDK 回退）"
						: "可运行 · 系统 csc (.NET 4.x / C# 5.0)";
					return cap;
				}
				if (!string.IsNullOrEmpty(dotnet))
				{
					bool hasSdk = HasDotnetSdkInstalled(dotnet);
					if (hasSdk)
					{
						cap.Level = PreviewCapabilityLevel.Detected;
						cap.CanRun = true;
						cap.ToolSource = "系统 .NET SDK";
						cap.ToolPath = dotnet;
						cap.StatusSummary = "可运行 · 系统 .NET SDK";
						return cap;
					}
					cap.MissingRequirement = "仅检测到 dotnet 运行时，缺少 .NET SDK 与系统 csc.exe";
					cap.StatusSummary = "缺少 C# 编译器";
					return cap;
				}
				cap.MissingRequirement = "未检测到系统 csc.exe 或 .NET SDK";
				cap.StatusSummary = "缺少 C# 编译器";
				return cap;
			}

			if (language == PreviewLanguage.Java)
			{
				string javac;
				string javaExe;
				string jdkSource;
				string jdkReason;
				if (TryLocateJdk(out javac, out javaExe, out jdkSource, out jdkReason))
				{
					cap.Level = PreviewCapabilityLevel.Detected;
					cap.CanRun = true;
					cap.ToolSource = jdkSource;
					cap.ToolPath = javac;
					cap.StatusSummary = "可运行 · " + jdkSource;
					return cap;
				}
				cap.MissingRequirement = jdkReason;
				cap.StatusSummary = "缺少 Java 编译器 (JDK)";
				return cap;
			}

			if (language == PreviewLanguage.C || language == PreviewLanguage.Cpp)
			{
				bool isCpp = (language == PreviewLanguage.Cpp);
				string exeName = isCpp ? "g++.exe" : "gcc.exe";
				string toolName = isCpp ? "g++" : "gcc";
				string compiler = FindCCppCompiler(isCpp);
				if (!string.IsNullOrEmpty(compiler))
				{
					cap.Level = PreviewCapabilityLevel.Detected;
					cap.CanRun = true;
					cap.ToolSource = "系统 " + toolName;
					cap.ToolPath = compiler;
					cap.StatusSummary = "可运行 · 系统 " + toolName;
					return cap;
				}
				cap.MissingRequirement = "未在 PATH 或常见 MinGW/MSYS2 目录中找到 " + exeName;
				cap.StatusSummary = "缺少 " + toolName + " 编译器";
				return cap;
			}

			return cap;
		}

		private void MarkCapabilityVerified(PreviewLanguage language, PreviewRenderKind kind)
		{
			string cacheKey = language.ToString() + ":" + kind.ToString();
			lock (capabilityCache)
			{
				PreviewCapability cap;
				if (capabilityCache.TryGetValue(cacheKey, out cap) && cap != null)
				{
					cap.Level = PreviewCapabilityLevel.Verified;
				}
			}
		}

		/// <summary>
		/// 向正在运行的交互式控制台进程实时发送一行输入（写入不长时间占用 runLock，避免阻塞停止）。
		/// </summary>
		public bool SendInputLine(string line)
		{
			StreamWriter writer = null;
			lock (runLock)
			{
				if (activeStdin == null || activeStdinClosed || activeProcess == null)
				{
					return false;
				}
				try
				{
					if (activeProcess.HasExited) return false;
				}
				catch
				{
					return false;
				}
				writer = activeStdin;
			}
			try
			{
				writer.WriteLine(line ?? "");
				writer.Flush();
				return true;
			}
			catch
			{
				return false;
			}
		}

		public bool CloseInputStream()
		{
			StreamWriter writer = null;
			lock (runLock)
			{
				if (activeStdin == null || activeStdinClosed)
				{
					return false;
				}
				writer = activeStdin;
				activeStdin = null;
				activeStdinClosed = true;
			}
			try
			{
				writer.Close();
				return true;
			}
			catch
			{
				return false;
			}
		}

		public bool IsInputStreamOpen
		{
			get
			{
				lock (runLock)
				{
					if (activeStdin == null || activeStdinClosed || activeProcess == null) return false;
					try { return !activeProcess.HasExited; } catch { return false; }
				}
			}
		}

		public void StopCurrentProcess()
		{
			StreamWriter stdinToClose = null;
			Process procToKill = null;
			ProcessJob jobToDispose = null;

			lock (runLock)
			{
				stdinToClose = activeStdin;
				activeStdin = null;
				activeStdinClosed = true;
				procToKill = activeProcess;
				activeProcess = null;
				jobToDispose = activeJob;
				activeJob = null;
			}

			try { if (stdinToClose != null) stdinToClose.Close(); } catch { }
			try { if (procToKill != null && !procToKill.HasExited) procToKill.Kill(); } catch { }
			try { if (jobToDispose != null) jobToDispose.Dispose(); } catch { }
			try { if (procToKill != null) procToKill.Dispose(); } catch { }
		}

		public Task<CodePreviewResult> RunAsync(CodePreviewRequest request, Action<string, bool> onOutputChunk, CancellationToken cancellationToken)
		{
			return Task.Run(delegate
			{
				return RunInternal(request, onOutputChunk, cancellationToken);
			}, cancellationToken);
		}

		private CodePreviewResult RunInternal(CodePreviewRequest request, Action<string, bool> onOutputChunk, CancellationToken ct)
		{
			if (request == null) throw new ArgumentNullException("request");
			long runId = request.RunId > 0 ? request.RunId : AllocateRunId();
			request.RunId = runId;

			Stopwatch sw = Stopwatch.StartNew();
			PreviewLanguage lang = (request.ExplicitLanguage != PreviewLanguage.Unknown)
				? request.ExplicitLanguage
				: NormalizeLanguage(request.RawLanguage, request.Code);
			PreviewRenderKind kind = DetectRenderKind(lang, request.Code);

			CodePreviewResult res = new CodePreviewResult
			{
				RunId = runId,
				Language = lang,
				RenderKind = kind,
				EndReason = PreviewEndReason.RuntimeError
			};

			if (!request.PolicyAllowsRun)
			{
				res.Success = false;
				res.EndReason = PreviewEndReason.PolicyBlocked;
				res.Summary = "当前策略为只读模式，已阻止运行代码";
				res.Stderr = res.Summary;
				return res;
			}

			if (!request.UserRequestedRun)
			{
				res.Success = false;
				res.EndReason = PreviewEndReason.PolicyBlocked;
				res.Summary = "未收到明确运行指令，已跳过执行";
				res.Stderr = res.Summary;
				return res;
			}

			if (lang == PreviewLanguage.Unknown)
			{
				res.Success = false;
				res.EndReason = PreviewEndReason.UnsupportedLanguage;
				res.Summary = "当前代码块未识别为可运行语言，请先手动选择语言。";
				res.Stderr = res.Summary;
				return res;
			}

			PreviewCapability cap = ProbeCapability(lang, kind);
			res.ToolSource = cap.ToolSource;
			if (!CanStartPreview(request.PolicyAllowsRun, request.UserRequestedRun, cap.CanRun, false))
			{
				res.Success = false;
				res.EndReason = PreviewEndReason.MissingEnvironment;
				res.Summary = cap.StatusSummary;
				res.Stderr = cap.MissingRequirement ?? cap.StatusSummary;
				if (onOutputChunk != null && !string.IsNullOrEmpty(res.Stderr)) onOutputChunk(res.Stderr, true);
				return res;
			}

			StopCurrentProcess();
			lock (runLock)
			{
				activeRunId = runId;
			}

			string runDir = PrepareRunDirectory(runId);

			try
			{
				if (lang == PreviewLanguage.Html)
				{
					bool isSvg = string.Equals((request.RawLanguage ?? "").Trim(), "svg", StringComparison.OrdinalIgnoreCase);
					string htmlPath = Path.Combine(runDir, "preview.html");
					File.WriteAllText(htmlPath, BuildHtmlPreviewDocument(request.Code, isSvg), new UTF8Encoding(false));
					res.HtmlFilePath = htmlPath;
					res.Success = true;
					res.EndReason = PreviewEndReason.Completed;
					res.ExitCode = 0;
					res.Summary = "网页文件已生成，等待控件载入";
					return res;
				}

				PreviewInputMode effectiveInputMode = ResolveEffectiveInputMode(request, lang, kind);

				if (lang == PreviewLanguage.Python)
				{
					RunPython(request, res, runDir, cap, effectiveInputMode, onOutputChunk, ct);
				}
				else if (lang == PreviewLanguage.CSharp)
				{
					RunCSharp(request, res, runDir, cap, effectiveInputMode, onOutputChunk, ct);
				}
				else if (lang == PreviewLanguage.Java)
				{
					RunJava(request, res, runDir, cap, effectiveInputMode, onOutputChunk, ct);
				}
				else if (lang == PreviewLanguage.Cpp || lang == PreviewLanguage.C)
				{
					RunCCpp(request, res, runDir, cap, effectiveInputMode, onOutputChunk, ct, lang == PreviewLanguage.Cpp);
				}

				if (res.Success && res.EndReason == PreviewEndReason.Completed)
				{
					MarkCapabilityVerified(lang, kind);
				}
			}
			catch (OperationCanceledException)
			{
				res.Cancelled = true;
				res.Success = false;
				res.EndReason = PreviewEndReason.UserCancelled;
				res.Summary = "已手动停止运行";
			}
			catch (Exception ex)
			{
				res.Success = false;
				res.EndReason = PreviewEndReason.RuntimeError;
				res.Stderr = string.IsNullOrEmpty(res.Stderr) ? ex.Message : (res.Stderr + "\r\n" + ex.Message);
				res.Summary = "运行异常：" + ex.Message;
			}
			finally
			{
				sw.Stop();
				res.ElapsedMs = sw.ElapsedMilliseconds;
				if (!string.IsNullOrWhiteSpace(res.Stderr))
				{
					if (res.InjectedHeaderLines > 0)
					{
						res.Stderr = RemapInjectedPythonLineNumbers(res.Stderr, res.InjectedHeaderLines);
					}
					if (!res.Success)
					{
						res.ErrorLocations = CodeAgent.ParseErrorLocations(BuildErrorExcerpt(res.Stderr, "", 8192));
					}
				}
			}
			return res;
		}

		private static PreviewInputMode ResolveEffectiveInputMode(CodePreviewRequest request, PreviewLanguage lang, PreviewRenderKind kind)
		{
			if (request.InputModeExplicit)
			{
				return request.InputMode;
			}
			if (kind == PreviewRenderKind.Gui)
			{
				return PreviewInputMode.None;
			}
			if (!string.IsNullOrEmpty(request.StdinText))
			{
				return PreviewInputMode.PresetThenEof;
			}
			return IsInteractiveConsoleCode(lang, request.Code) ? PreviewInputMode.InteractiveLine : PreviewInputMode.None;
		}

		private string PrepareRunDirectory(long runId)
		{
			Directory.CreateDirectory(sandboxDir);
			// 清理已结束的历史子目录（仅清理本实例登记过的目录）
			TryCleanupOldRunDirs(null);

			string runDir = Path.Combine(sandboxDir, "run_" + runId.ToString());
			Directory.CreateDirectory(runDir);
			lock (runLock)
			{
				if (!ownedRunDirs.Contains(runDir))
				{
					ownedRunDirs.Add(runDir);
				}
			}
			return runDir;
		}

		private void TryCleanupOldRunDirs(string keepDir)
		{
			List<string> snapshot;
			lock (runLock)
			{
				snapshot = new List<string>(ownedRunDirs);
			}
			for (int i = 0; i < snapshot.Count; i++)
			{
				string dir = snapshot[i];
				if (!string.IsNullOrEmpty(keepDir) && string.Equals(dir, keepDir, StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				try
				{
					if (Directory.Exists(dir))
					{
						Directory.Delete(dir, true);
					}
					lock (runLock)
					{
						ownedRunDirs.Remove(dir);
					}
				}
				catch
				{
				}
			}
		}

		private void RunPython(
			CodePreviewRequest request,
			CodePreviewResult res,
			string runDir,
			PreviewCapability cap,
			PreviewInputMode inputMode,
			Action<string, bool> onChunk,
			CancellationToken ct)
		{
			string pyExe = cap.ToolPath;
			string codeToWrite = request.Code ?? "";

			// 内置精简 Python 不含 tkinter/turtle；若为 GUI 代码且本机系统 Python 支持 tkinter，自动切到系统 Python
			if (res.RenderKind == PreviewRenderKind.Gui && Regex.IsMatch(codeToWrite, @"\b(tkinter|turtle)\b"))
			{
				if (!PythonHasModule(pyExe, "tkinter"))
				{
					string sysPy = FindSystemPythonWithModule("tkinter");
					if (!string.IsNullOrEmpty(sysPy))
					{
						pyExe = sysPy;
						res.ToolSource = "系统 Python (支持 tkinter)";
						if (onChunk != null)
						{
							onChunk("[环境切换] 内置精简 Python 不含 tkinter，已自动切换本机系统 Python 运行 GUI 窗口...\r\n", false);
						}
					}
				}
			}

			string scriptPath = Path.Combine(runDir, "preview_main.py");
			string chartDir = Path.Combine(runDir, "_charts");

			if (res.RenderKind == PreviewRenderKind.Chart)
			{
				Directory.CreateDirectory(chartDir);
				string escapedChartDir = chartDir.Replace("\\", "\\\\");
				string hook =
					"# -*- coding: utf-8 -*-\n" +
					"import os as _ad_os, atexit as _ad_atexit\n" +
					"try:\n" +
					"    import matplotlib as _ad_mpl\n" +
					"    _ad_mpl.use('Agg')\n" +
					"    import matplotlib.pyplot as _ad_plt\n" +
					"    _ad_plt.rcParams['font.sans-serif'] = ['Microsoft YaHei', 'SimHei', 'DejaVu Sans']\n" +
					"    _ad_plt.rcParams['axes.unicode_minus'] = False\n" +
					"    _ad_fig_idx = [0]\n" +
					"    def _ad_capture_show(*args, **kwargs):\n" +
					"        for _num in _ad_plt.get_fignums():\n" +
					"            _ad_fig_idx[0] += 1\n" +
					"            _ad_plt.figure(_num).savefig(_ad_os.path.join('" + escapedChartDir + "', f'chart_{_ad_fig_idx[0]}.png'), dpi=130, bbox_inches='tight')\n" +
					"        _ad_plt.close('all')\n" +
					"    _ad_plt.show = _ad_capture_show\n" +
					"    _ad_atexit.register(_ad_capture_show)\n" +
					"except Exception as _ad_hook_err:\n" +
					"    import sys as _ad_sys\n" +
					"    _ad_sys.stderr.write('[图表捕获初始化失败] ' + str(_ad_hook_err) + '\\n')\n";
				res.InjectedHeaderLines = hook.Split('\n').Length;
				codeToWrite = hook + "\n" + codeToWrite;
			}

			File.WriteAllText(scriptPath, codeToWrite, new UTF8Encoding(false));
			Dictionary<string, string> env = new Dictionary<string, string>
			{
				{ "PYTHONIOENCODING", "utf-8" },
				{ "PYTHONUTF8", "1" },
				{ "PYTHONDONTWRITEBYTECODE", "1" }
			};

			int timeoutMs = ComputeExecutionTimeoutMs(request, res.RenderKind, inputMode);
			ExecuteProcess(pyExe, "-u -B \"" + scriptPath + "\"", runDir, env, request, inputMode, timeoutMs, false, res, onChunk, ct);

			CollectPreviewImages(runDir, chartDir, res);
			if (res.ImagePaths.Count > 0 && res.RenderKind == PreviewRenderKind.Console)
			{
				res.RenderKind = PreviewRenderKind.Chart;
			}
		}

		internal static void CollectPreviewImages(string runDir, string chartDir, CodePreviewResult res)
		{
			List<string> candidates = new List<string>();
			if (Directory.Exists(chartDir))
			{
				string[] imgs = Directory.GetFiles(chartDir, "*.png");
				Array.Sort(imgs, CompareNaturalFileName);
				candidates.AddRange(imgs);
			}
			if (Directory.Exists(runDir))
			{
				string[] rootFiles = Directory.GetFiles(runDir);
				Array.Sort(rootFiles, CompareNaturalFileName);
				for (int i = 0; i < rootFiles.Length; i++)
				{
					string f = rootFiles[i];
					string ext = (Path.GetExtension(f) ?? "").ToLowerInvariant();
					if ((ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp") && !candidates.Contains(f))
					{
						candidates.Add(f);
					}
				}
			}

			long totalBytes = 0;
			int skipped = 0;
			for (int i = 0; i < candidates.Count; i++)
			{
				string path = candidates[i];
				if (res.ImagePaths.Count >= MaxPreviewImages)
				{
					skipped++;
					res.ImageSkipReason = string.Format("超出单轮最多 {0} 张图表上限", MaxPreviewImages);
					continue;
				}
				try
				{
					FileInfo fi = new FileInfo(path);
					if (totalBytes + fi.Length > MaxPreviewImagesTotalBytes)
					{
						skipped++;
						res.ImageSkipReason = "超出单轮图表总文件体积 32 MiB 上限";
						continue;
					}
					totalBytes += fi.Length;
					res.ImagePaths.Add(path);
				}
				catch
				{
					skipped++;
				}
			}
			res.SkippedImageCount = skipped;
		}

		/// <summary>
		/// 识别仅为局部方法片段的 C# 代码块（无 class/namespace/Main，且以方法声明开头），避免报晦涩的 CS1518。
		/// </summary>
		internal static bool IsStandaloneCSharpMethodSnippet(string code)
		{
			string s = (code ?? "").Trim();
			if (string.IsNullOrEmpty(s)) return false;
			if (Regex.IsMatch(s, @"\b(class|struct|namespace|interface|enum|record)\s+[A-Za-z_]", RegexOptions.Multiline)) return false;
			if (Regex.IsMatch(s, @"\bstatic\s+(?:async\s+)?(?:void|int|Task(?:<int>)?)\s+Main\s*\(", RegexOptions.Multiline)) return false;
			return Regex.IsMatch(s, @"^\s*(?://[^\n]*\n|\s)*(?:public|private|protected|internal|static)\s+(?:static\s+)?[A-Za-z0-9_<>\[\],\.\?]+\s+[A-Za-z_][A-Za-z0-9_]*\s*\(", RegexOptions.Multiline);
		}

		/// <summary>
		/// 对包含类定义与 static void Test() 但缺少 Main() 的教学/机试 C# 代码块，自动追加 Main 入口调用 Test()。
		/// </summary>
		internal static bool TryInjectCSharpTestMainHarness(string code, out string wrapped, out string targetCall)
		{
			wrapped = code ?? "";
			targetCall = null;
			if (string.IsNullOrWhiteSpace(wrapped)) return false;
			if (Regex.IsMatch(wrapped, @"\bstatic\s+(?:async\s+)?(?:void|int|Task(?:<int>)?)\s+Main\s*\(", RegexOptions.Multiline))
			{
				return false;
			}
			Match testMethod = Regex.Match(wrapped, @"\bpublic\s+static\s+void\s+Test\s*\(\s*\)", RegexOptions.Multiline);
			if (!testMethod.Success) return false;

			// 查找包含 Test() 的最后一个 class 名称与外层 namespace（如有）
			string prefix = wrapped.Substring(0, testMethod.Index);
			MatchCollection classes = Regex.Matches(prefix, @"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)\b");
			if (classes.Count == 0) return false;
			string className = classes[classes.Count - 1].Groups[1].Value;

			Match nsMatch = Regex.Match(prefix, @"\bnamespace\s+([A-Za-z_][A-Za-z0-9_\.]*)\b");
			string fullType = nsMatch.Success ? (nsMatch.Groups[1].Value + "." + className) : className;
			targetCall = fullType + ".Test()";
			wrapped = wrapped + "\r\n\r\ninternal static class _AiDeskPreviewEntry\r\n{\r\n    static void Main()\r\n    {\r\n        " + targetCall + ";\r\n    }\r\n}\r\n";
			return true;
		}

		private void RunCSharp(
			CodePreviewRequest request,
			CodePreviewResult res,
			string runDir,
			PreviewCapability cap,
			PreviewInputMode inputMode,
			Action<string, bool> onChunk,
			CancellationToken ct)
		{
			string effectiveCode = request.Code ?? "";
			if (IsStandaloneCSharpMethodSnippet(effectiveCode))
			{
				res.Success = false;
				res.EndReason = PreviewEndReason.CompileError;
				res.ExitCode = 1;
				res.Summary = "当前代码块仅为局部方法片段（缺少 class 与 Main 入口）";
				res.Stderr = "当前代码块仅为局部方法片段（缺少 class 和 Main 入口），无法单独编译运行。\r\n建议：请点击包含完整 class 与 Main() 的代码块进行预览，或点击“请 AI 分析”让助手补全为完整可运行单文件程序。";
				if (onChunk != null) onChunk(res.Stderr + "\r\n", true);
				return;
			}

			string harnessedCode;
			string harnessCall;
			if (TryInjectCSharpTestMainHarness(effectiveCode, out harnessedCode, out harnessCall))
			{
				effectiveCode = harnessedCode;
				if (onChunk != null)
				{
					onChunk("[自动入口] 检测到代码缺少 Main()，已自动生成入口调用 " + harnessCall + "\r\n", false);
				}
			}

			CodePreviewRequest effectiveRequest = new CodePreviewRequest
			{
				RunId = request.RunId,
				RawLanguage = request.RawLanguage,
				ExplicitLanguage = request.ExplicitLanguage,
				Code = effectiveCode,
				InputMode = request.InputMode,
				InputModeExplicit = request.InputModeExplicit,
				StdinText = request.StdinText,
				CompileTimeoutMs = request.CompileTimeoutMs,
				ConsoleTimeoutMs = request.ConsoleTimeoutMs,
				InteractiveTimeoutMs = request.InteractiveTimeoutMs,
				PolicyAllowsRun = request.PolicyAllowsRun,
				UserRequestedRun = request.UserRequestedRun,
				RequireProcessGuard = request.RequireProcessGuard,
				ProcessGuardHook = request.ProcessGuardHook
			};

			string csc = LocateFrameworkCsc();
			string dotnetExe = FindExecutableInPath("dotnet.exe");

			if (string.IsNullOrEmpty(csc))
			{
				if (!string.IsNullOrEmpty(dotnetExe) && HasDotnetSdkInstalled(dotnetExe))
				{
					TryRunCSharpWithDotnet(dotnetExe, effectiveRequest, res, runDir, inputMode, onChunk, ct);
					return;
				}
				res.Success = false;
				res.EndReason = PreviewEndReason.MissingEnvironment;
				res.Stderr = "未找到系统内置 .NET Framework csc.exe 或可用 .NET SDK。";
				res.Summary = "缺少 C# 编译器";
				return;
			}

			string csPath = Path.Combine(runDir, "Program.cs");
			string exePath = Path.Combine(runDir, "PreviewApp.exe");
			File.WriteAllText(csPath, effectiveCode, new UTF8Encoding(false));

			bool isGui = (res.RenderKind == PreviewRenderKind.Gui);
			string target = isGui ? "winexe" : "exe";
			string cscArgs = string.Format(
				"/nologo /utf8output /target:{0} /out:\"{1}\" /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Data.dll /reference:System.Xml.dll \"{2}\"",
				target, exePath, csPath);

			Stopwatch compileSw = Stopwatch.StartNew();
			CodePreviewResult compileRes = new CodePreviewResult { RunId = res.RunId, Language = PreviewLanguage.CSharp, RenderKind = PreviewRenderKind.Console };
			ExecuteProcess(csc, cscArgs, runDir, null, effectiveRequest, PreviewInputMode.None, Math.Max(5000, effectiveRequest.CompileTimeoutMs), true, compileRes, null, ct);
			compileSw.Stop();
			res.CompileElapsedMs = compileSw.ElapsedMilliseconds;
			res.GuardReport = compileRes.GuardReport;

			if (compileRes.EndReason == PreviewEndReason.GuardNotReady || compileRes.EndReason == PreviewEndReason.UserCancelled || compileRes.EndReason == PreviewEndReason.TimedOut)
			{
				CopyTerminalFailure(compileRes, res);
				return;
			}

			if (!compileRes.Success || !File.Exists(exePath))
			{
				string cscErr = string.IsNullOrWhiteSpace(compileRes.Stderr) ? compileRes.Stdout : compileRes.Stderr;
				// 1. 疑似现代 C# 语法（$"..." / ?. / 顶层语句 / record 等）且本机装有 .NET SDK 时，优先用本地 .NET SDK 离线构建运行
				if (!string.IsNullOrEmpty(dotnetExe) && LooksLikeModernCSharpError(effectiveCode, cscErr) && HasDotnetSdkInstalled(dotnetExe))
				{
					if (TryRunCSharpWithDotnet(dotnetExe, effectiveRequest, res, runDir, inputMode, onChunk, ct))
					{
						return;
					}
				}
				// 2. 无 .NET SDK 时，尝试对常见现代 C# 教学语法（$"..." 插值与顶层语句）做确定性 C# 5.0 兼容适配后重编
				string adaptedCode;
				if (LooksLikeModernCSharpError(effectiveCode, cscErr) && TryAdaptModernCSharpForFrameworkCsc(effectiveCode, out adaptedCode))
				{
					File.WriteAllText(csPath, adaptedCode, new UTF8Encoding(false));
					CodePreviewResult retryCompile = new CodePreviewResult { RunId = res.RunId, Language = PreviewLanguage.CSharp, RenderKind = PreviewRenderKind.Console };
					ExecuteProcess(csc, cscArgs, runDir, null, effectiveRequest, PreviewInputMode.None, Math.Max(5000, effectiveRequest.CompileTimeoutMs), true, retryCompile, null, ct);
					if (retryCompile.Success && File.Exists(exePath))
					{
						if (onChunk != null)
						{
							onChunk("[兼容适配] 已将现代 C# 语法（插值字符串 / 顶层语句）自动适配为系统 csc.exe (C# 5.0) 运行...\r\n", false);
						}
						int adaptedTimeoutMs = ComputeExecutionTimeoutMs(effectiveRequest, res.RenderKind, inputMode);
						ExecuteProcess(exePath, "", runDir, null, effectiveRequest, inputMode, adaptedTimeoutMs, false, res, onChunk, ct);
						return;
					}
				}
				res.Success = false;
				res.EndReason = PreviewEndReason.CompileError;
				res.ExitCode = compileRes.ExitCode;
				res.Stderr = cscErr;
				res.Summary = "C# 编译失败（系统内置 csc.exe 支持 C# 5.0 / .NET 4.x 语法）";
				if (onChunk != null && !string.IsNullOrEmpty(res.Stderr)) onChunk(res.Stderr, true);
				return;
			}

			if (onChunk != null)
			{
				if (isGui) onChunk("[编译成功] 正在启动 C# WinForms 桌面窗口（关闭窗口或点击“停止”结束）...\r\n", false);
				else if (inputMode == PreviewInputMode.InteractiveLine) onChunk("[编译成功] 交互模式已启动，可直接在控制台输入并按回车：\r\n", false);
				else onChunk("[编译成功] 开始运行程序...\r\n", false);
			}
			int timeoutMs = ComputeExecutionTimeoutMs(effectiveRequest, res.RenderKind, inputMode);
			ExecuteProcess(exePath, "", runDir, null, effectiveRequest, inputMode, timeoutMs, false, res, onChunk, ct);
		}

		private static bool LooksLikeModernCSharpError(string code, string compilerErr)
		{
			string s = code ?? "";
			string e = compilerErr ?? "";
			if (e.IndexOf("CS8", StringComparison.OrdinalIgnoreCase) >= 0 ||
				e.IndexOf("CS1056", StringComparison.OrdinalIgnoreCase) >= 0 ||
				e.IndexOf("CS1518", StringComparison.OrdinalIgnoreCase) >= 0 ||
				e.IndexOf("CS1525", StringComparison.OrdinalIgnoreCase) >= 0 ||
				e.IndexOf("CS1022", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return true;
			}
			if (s.IndexOf("$\"", StringComparison.Ordinal) >= 0 ||
				s.IndexOf("record ", StringComparison.Ordinal) >= 0 ||
				s.IndexOf("=>", StringComparison.Ordinal) >= 0 ||
				s.IndexOf("var ", StringComparison.Ordinal) >= 0)
			{
				return e.IndexOf("CS", StringComparison.OrdinalIgnoreCase) >= 0;
			}
			return false;
		}

		/// <summary>
		/// 将教学高频现代 C# 语法（$"..." 插值字符串与顶层语句）确定性适配为 C# 5.0，供无 .NET SDK 的纯 Windows 机房回退运行。
		/// </summary>
		internal static bool TryAdaptModernCSharpForFrameworkCsc(string code, out string adapted)
		{
			adapted = code ?? "";
			if (string.IsNullOrWhiteSpace(adapted)) return false;
			bool changed = false;

			// 1. 适配简单的 $"...{expr}..." 插值字符串为 string.Format("...{0}...", expr)
			string converted = Regex.Replace(adapted, @"\$""((?:[^""\\]|\\.)*)""", delegate(Match m)
			{
				string body = m.Groups[1].Value;
				if (body.IndexOf('{') < 0)
				{
					changed = true;
					return "\"" + body + "\"";
				}
				List<string> args = new List<string>();
				StringBuilder fmt = new StringBuilder();
				int idx = 0;
				while (idx < body.Length)
				{
					if (body[idx] == '{')
					{
						if (idx + 1 < body.Length && body[idx + 1] == '{')
						{
							fmt.Append("{{");
							idx += 2;
							continue;
						}
						int depth = 1;
						int start = idx + 1;
						int cur = start;
						while (cur < body.Length && depth > 0)
						{
							if (body[cur] == '{') depth++;
							else if (body[cur] == '}') depth--;
							cur++;
						}
						if (depth != 0)
						{
							return m.Value;
						}
						string inner = body.Substring(start, cur - start - 1);
						string expr = inner;
						string formatSpec = "";
						int colonIdx = FindTopLevelFormatColon(inner);
						if (colonIdx > 0)
						{
							expr = inner.Substring(0, colonIdx).Trim();
							formatSpec = inner.Substring(colonIdx);
						}
						int argIndex = args.Count;
						args.Add(expr);
						fmt.Append("{").Append(argIndex).Append(formatSpec).Append("}");
						idx = cur;
					}
					else
					{
						fmt.Append(body[idx]);
						idx++;
					}
				}
				if (args.Count == 0) return m.Value;
				changed = true;
				return "string.Format(\"" + fmt.ToString() + "\", " + string.Join(", ", args.ToArray()) + ")";
			});
			adapted = converted;

			// 2. 若无 namespace/class/struct/enum/interface 声明，视为 C# 9+ 顶层语句并包裹 Main 方法
			if (!Regex.IsMatch(adapted, @"\b(class|struct|namespace|interface|enum)\s+[A-Za-z_]", RegexOptions.Multiline))
			{
				string[] lines = adapted.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
				StringBuilder usings = new StringBuilder();
				StringBuilder bodyLines = new StringBuilder();
				bool hasSystemUsing = false;
				for (int i = 0; i < lines.Length; i++)
				{
					string trimmed = lines[i].Trim();
					if (trimmed.StartsWith("using ", StringComparison.Ordinal) && trimmed.EndsWith(";", StringComparison.Ordinal) && !trimmed.Contains("("))
					{
						usings.AppendLine(lines[i]);
						if (trimmed == "using System;") hasSystemUsing = true;
					}
					else
					{
						bodyLines.Append("        ").AppendLine(lines[i]);
					}
				}
				if (!hasSystemUsing) usings.Insert(0, "using System;\r\n");
				adapted = usings.ToString() +
					"class PreviewProgram\r\n{\r\n    static void Main(string[] args)\r\n    {\r\n" +
					bodyLines.ToString() +
					"    }\r\n}\r\n";
				changed = true;
			}
			return changed;
		}

		private static int FindTopLevelFormatColon(string inner)
		{
			int paren = 0;
			int bracket = 0;
			for (int i = 0; i < inner.Length; i++)
			{
				char ch = inner[i];
				if (ch == '(') paren++;
				else if (ch == ')' && paren > 0) paren--;
				else if (ch == '[') bracket++;
				else if (ch == ']' && bracket > 0) bracket--;
				else if (ch == ':' && paren == 0 && bracket == 0)
				{
					// 跳过三元运算符 ?:
					if (inner.IndexOf('?') >= 0 && inner.IndexOf('?') < i) continue;
					return i;
				}
			}
			return -1;
		}

		private static string ExtractConciseDotnetCompilerErrors(string rawOutput)
		{
			if (string.IsNullOrWhiteSpace(rawOutput)) return "";
			string[] lines = rawOutput.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			List<string> errLines = new List<string>();
			HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
			for (int i = 0; i < lines.Length; i++)
			{
				string line = lines[i].Trim();
				if (string.IsNullOrEmpty(line)) continue;
				if (line.IndexOf(": error ", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					// 精简路径与尾部 [xxx.csproj] 噪声，保留 Program.cs(line,col): error CSxxxx: ...
					int projIdx = line.LastIndexOf(" [", StringComparison.Ordinal);
					if (projIdx > 0 && line.EndsWith(".csproj]", StringComparison.OrdinalIgnoreCase))
					{
						line = line.Substring(0, projIdx).TrimEnd();
					}
					line = Regex.Replace(line, @"^.*?(Program\.cs\(\d+,\d+\):)", "$1", RegexOptions.IgnoreCase);
					if (seen.Add(line))
					{
						errLines.Add(line);
					}
				}
			}
			if (errLines.Count > 0)
			{
				return string.Join("\r\n", errLines.ToArray());
			}
			return rawOutput.Trim();
		}

		private static string DetectInstalledDotnetTfm(string dotnetExe)
		{
			try
			{
				ProcessStartInfo psi = new ProcessStartInfo
				{
					FileName = dotnetExe,
					Arguments = "--list-sdks",
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true
				};
				using (Process p = Process.Start(psi))
				{
					string output = p.StandardOutput.ReadToEnd();
					p.WaitForExit(4000);
					MatchCollection matches = Regex.Matches(output ?? "", @"(?m)^(\d+)\.\d+");
					int bestMajor = 0;
					foreach (Match m in matches)
					{
						int major;
						if (int.TryParse(m.Groups[1].Value, out major) && major >= 6 && major > bestMajor)
						{
							bestMajor = major;
						}
					}
					if (bestMajor >= 6) return "net" + bestMajor.ToString() + ".0";
				}
			}
			catch
			{
			}
			return "net8.0";
		}

		private bool TryRunCSharpWithDotnet(
			string dotnetExe,
			CodePreviewRequest request,
			CodePreviewResult res,
			string runDir,
			PreviewInputMode inputMode,
			Action<string, bool> onChunk,
			CancellationToken ct)
		{
			try
			{
				string projDir = Path.Combine(runDir, "_dotnet");
				Directory.CreateDirectory(projDir);
				bool isGui = (res.RenderKind == PreviewRenderKind.Gui);
				string tfm = DetectInstalledDotnetTfm(dotnetExe);
				string csproj = isGui
					? "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>WinExe</OutputType><TargetFramework>" + tfm + "-windows</TargetFramework><UseWindowsForms>true</UseWindowsForms><ImplicitUsings>enable</ImplicitUsings><Nullable>disable</Nullable></PropertyGroup></Project>"
					: "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>" + tfm + "</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>disable</Nullable></PropertyGroup></Project>";
				File.WriteAllText(Path.Combine(projDir, "Preview.csproj"), csproj, new UTF8Encoding(false));
				File.WriteAllText(Path.Combine(projDir, "Program.cs"), request.Code ?? "", new UTF8Encoding(false));

				if (onChunk != null)
				{
					onChunk("[现代 C#] 检测到现代 C# 语法，正在使用系统 .NET SDK (" + tfm + ") 离线构建...\r\n", false);
				}

				Stopwatch buildSw = Stopwatch.StartNew();
				CodePreviewResult buildRes = new CodePreviewResult { RunId = res.RunId, Language = PreviewLanguage.CSharp, RenderKind = PreviewRenderKind.Console };
				ExecuteProcess(dotnetExe, "build --nologo -c Release -p:RestoreIgnoreFailedSources=true -p:NuGetAudit=false", projDir, null, request, PreviewInputMode.None, Math.Max(20000, request.CompileTimeoutMs), true, buildRes, null, ct);
				buildSw.Stop();
				res.CompileElapsedMs += buildSw.ElapsedMilliseconds;
				res.ToolSource = "系统 .NET SDK (" + tfm + ")";

				if (!buildRes.Success)
				{
					string rawErr = string.IsNullOrWhiteSpace(buildRes.Stderr) ? buildRes.Stdout : (buildRes.Stderr + "\r\n" + buildRes.Stdout);
					// 若为 SDK 缺失/环境异常（NETSDK1045 等），返回 false 允许回退；否则为真实代码编译错误，必须直接透传给用户与 AI，绝不可被旧 csc.exe 的 CS1056 覆盖！
					if (rawErr.IndexOf("NETSDK1045", StringComparison.OrdinalIgnoreCase) >= 0 ||
						rawErr.IndexOf("NETSDK1004", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						return false;
					}
					string cleanErr = ExtractConciseDotnetCompilerErrors(rawErr);
					res.Success = false;
					res.EndReason = PreviewEndReason.CompileError;
					res.ExitCode = buildRes.ExitCode;
					res.Stderr = cleanErr;
					res.Summary = "C# 编译失败 (" + res.ToolSource + ")";
					if (onChunk != null && !string.IsNullOrEmpty(res.Stderr)) onChunk(res.Stderr + "\r\n", true);
					return true;
				}

				if (onChunk != null)
				{
					if (isGui) onChunk("[编译成功] 正在启动 .NET WinForms 窗口...\r\n", false);
					else if (inputMode == PreviewInputMode.InteractiveLine) onChunk("[编译成功] 交互模式已启动，可直接在控制台输入并按回车：\r\n", false);
					else onChunk("[编译成功] 开始运行程序...\r\n", false);
				}
				int timeoutMs = ComputeExecutionTimeoutMs(request, res.RenderKind, inputMode);
				ExecuteProcess(dotnetExe, "run --no-build -c Release", projDir, null, request, inputMode, timeoutMs, false, res, onChunk, ct);
				return true;
			}
			catch
			{
				return false;
			}
		}

		private void RunJava(
			CodePreviewRequest request,
			CodePreviewResult res,
			string runDir,
			PreviewCapability cap,
			PreviewInputMode inputMode,
			Action<string, bool> onChunk,
			CancellationToken ct)
		{
			string javac;
			string javaExe;
			string jdkSource;
			string jdkReason;
			if (!TryLocateJdk(out javac, out javaExe, out jdkSource, out jdkReason))
			{
				res.Success = false;
				res.EndReason = PreviewEndReason.MissingEnvironment;
				res.Stderr = jdkReason;
				res.Summary = "缺少 JDK 环境";
				if (onChunk != null) onChunk(res.Stderr, true);
				return;
			}
			res.ToolSource = jdkSource;

			string className = ExtractJavaPublicClassName(request.Code);
			string pkgName = ExtractJavaPackageName(request.Code);
			string fullClassName = string.IsNullOrEmpty(pkgName) ? className : (pkgName + "." + className);
			string javaFile = Path.Combine(runDir, className + ".java");
			File.WriteAllText(javaFile, request.Code ?? "", new UTF8Encoding(false));

			Stopwatch compileSw = Stopwatch.StartNew();
			CodePreviewResult compileRes = new CodePreviewResult { RunId = res.RunId, Language = PreviewLanguage.Java, RenderKind = PreviewRenderKind.Console };
			ExecuteProcess(javac, "-J-Dfile.encoding=UTF-8 -encoding UTF-8 -d \"" + runDir + "\" \"" + javaFile + "\"", runDir, null, request, PreviewInputMode.None, Math.Max(5000, request.CompileTimeoutMs), true, compileRes, null, ct);
			compileSw.Stop();
			res.CompileElapsedMs = compileSw.ElapsedMilliseconds;
			res.GuardReport = compileRes.GuardReport;

			if (compileRes.EndReason == PreviewEndReason.GuardNotReady || compileRes.EndReason == PreviewEndReason.UserCancelled || compileRes.EndReason == PreviewEndReason.TimedOut)
			{
				CopyTerminalFailure(compileRes, res);
				return;
			}
			if (!compileRes.Success)
			{
				res.Success = false;
				res.EndReason = PreviewEndReason.CompileError;
				res.ExitCode = compileRes.ExitCode;
				res.Stderr = string.IsNullOrWhiteSpace(compileRes.Stderr) ? compileRes.Stdout : compileRes.Stderr;
				res.Summary = "Java 编译失败";
				if (onChunk != null && !string.IsNullOrEmpty(res.Stderr)) onChunk(res.Stderr, true);
				return;
			}

			bool isGui = (res.RenderKind == PreviewRenderKind.Gui);
			if (onChunk != null)
			{
				if (isGui) onChunk("[编译成功] 正在启动 Java Swing/AWT 窗口...\r\n", false);
				else if (inputMode == PreviewInputMode.InteractiveLine) onChunk("[编译成功] 交互模式已启动，可直接在控制台输入并按回车：\r\n", false);
				else onChunk("[编译成功] 开始运行 " + fullClassName + "...\r\n", false);
			}
			int timeoutMs = ComputeExecutionTimeoutMs(request, res.RenderKind, inputMode);
			ExecuteProcess(javaExe, "-Dfile.encoding=UTF-8 -Dsun.stdout.encoding=UTF-8 -Dsun.stderr.encoding=UTF-8 -cp \"" + runDir + "\" " + fullClassName, runDir, null, request, inputMode, timeoutMs, false, res, onChunk, ct);
		}

		private void RunCCpp(
			CodePreviewRequest request,
			CodePreviewResult res,
			string runDir,
			PreviewCapability cap,
			PreviewInputMode inputMode,
			Action<string, bool> onChunk,
			CancellationToken ct,
			bool isCpp)
		{
			string compiler = cap.ToolPath;
			string srcPath = Path.Combine(runDir, isCpp ? "main.cpp" : "main.c");
			string exePath = Path.Combine(runDir, "preview_c.exe");
			File.WriteAllText(srcPath, request.Code ?? "", new UTF8Encoding(false));

			Stopwatch compileSw = Stopwatch.StartNew();
			CodePreviewResult compileRes = new CodePreviewResult { RunId = res.RunId, Language = res.Language, RenderKind = PreviewRenderKind.Console };
			string stdFlag = isCpp ? "-std=c++17 " : "";
			ExecuteProcess(compiler, stdFlag + "-finput-charset=UTF-8 -fexec-charset=UTF-8 \"" + srcPath + "\" -o \"" + exePath + "\"", runDir, null, request, PreviewInputMode.None, Math.Max(5000, request.CompileTimeoutMs), true, compileRes, null, ct);
			compileSw.Stop();
			res.CompileElapsedMs = compileSw.ElapsedMilliseconds;
			res.GuardReport = compileRes.GuardReport;

			if (compileRes.EndReason == PreviewEndReason.GuardNotReady || compileRes.EndReason == PreviewEndReason.UserCancelled || compileRes.EndReason == PreviewEndReason.TimedOut)
			{
				CopyTerminalFailure(compileRes, res);
				return;
			}
			if (!compileRes.Success || !File.Exists(exePath))
			{
				res.Success = false;
				res.EndReason = PreviewEndReason.CompileError;
				res.ExitCode = compileRes.ExitCode;
				res.Stderr = string.IsNullOrWhiteSpace(compileRes.Stderr) ? compileRes.Stdout : compileRes.Stderr;
				res.Summary = (isCpp ? "C++" : "C") + " 编译失败";
				if (onChunk != null && !string.IsNullOrEmpty(res.Stderr)) onChunk(res.Stderr, true);
				return;
			}

			int timeoutMs = ComputeExecutionTimeoutMs(request, res.RenderKind, inputMode);
			ExecuteProcess(exePath, "", runDir, null, request, inputMode, timeoutMs, false, res, onChunk, ct);
		}

		private static int ComputeExecutionTimeoutMs(CodePreviewRequest request, PreviewRenderKind kind, PreviewInputMode inputMode)
		{
			if (kind == PreviewRenderKind.Gui || inputMode == PreviewInputMode.InteractiveLine)
			{
				return request.InteractiveTimeoutMs > 0 ? request.InteractiveTimeoutMs : 300000;
			}
			return Math.Max(1000, request.ConsoleTimeoutMs);
		}

		private static void CopyTerminalFailure(CodePreviewResult src, CodePreviewResult dst)
		{
			dst.Success = false;
			dst.EndReason = src.EndReason;
			dst.Cancelled = src.Cancelled;
			dst.TimedOut = src.TimedOut;
			dst.OutputTruncated = src.OutputTruncated;
			dst.ExitCode = src.ExitCode;
			dst.Stdout = src.Stdout;
			dst.Stderr = src.Stderr;
			dst.Summary = src.Summary;
		}

		private static string LocateFrameworkCsc()
		{
			string csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
			if (File.Exists(csc)) return csc;
			csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework\v4.0.30319\csc.exe");
			return File.Exists(csc) ? csc : null;
		}

		private static bool HasDotnetSdkInstalled(string dotnetExe)
		{
			try
			{
				ProcessStartInfo psi = new ProcessStartInfo
				{
					FileName = dotnetExe,
					Arguments = "--list-sdks",
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true
				};
				using (Process p = Process.Start(psi))
				{
					string output = p.StandardOutput.ReadToEnd();
					p.WaitForExit(4000);
					return !string.IsNullOrWhiteSpace(output);
				}
			}
			catch
			{
				return false;
			}
		}

		private bool TryLocateJdk(out string javac, out string javaExe, out string sourceLabel, out string missingReason)
		{
			javac = null;
			javaExe = null;
			sourceLabel = null;
			missingReason = "未检测到本机 JDK（javac / java）。可将绿色版 OpenJDK 放入 runtime\\java\\ 目录或安装系统 JDK。";

			bool sawJavaRuntimeOnly = false;
			List<KeyValuePair<string, string>> binCandidates = new List<KeyValuePair<string, string>>();
			if (!string.IsNullOrWhiteSpace(appRoot))
			{
				binCandidates.Add(new KeyValuePair<string, string>(Path.Combine(appRoot, "runtime", "java", "bin"), "便携 JDK"));
			}
			string javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
			if (!string.IsNullOrWhiteSpace(javaHome))
			{
				binCandidates.Add(new KeyValuePair<string, string>(Path.Combine(javaHome.Trim('"'), "bin"), "JAVA_HOME JDK"));
			}
			for (int i = 0; i < binCandidates.Count; i++)
			{
				string dir = binCandidates[i].Key;
				string jc = Path.Combine(dir, "javac.exe");
				string jv = Path.Combine(dir, "java.exe");
				if (File.Exists(jc) && File.Exists(jv))
				{
					javac = jc;
					javaExe = jv;
					sourceLabel = binCandidates[i].Value;
					return true;
				}
				if (File.Exists(jv) && !File.Exists(jc))
				{
					sawJavaRuntimeOnly = true;
				}
			}

			string pathJavac = FindExecutableInPath("javac.exe");
			string pathJava = FindExecutableInPath("java.exe");
			if (!string.IsNullOrEmpty(pathJavac) && !string.IsNullOrEmpty(pathJava))
			{
				javac = pathJavac;
				javaExe = pathJava;
				sourceLabel = "系统 PATH JDK";
				return true;
			}
			if (!string.IsNullOrEmpty(pathJava) && string.IsNullOrEmpty(pathJavac))
			{
				sawJavaRuntimeOnly = true;
			}
			if (sawJavaRuntimeOnly)
			{
				missingReason = "仅检测到 Java 运行时 (java.exe)，缺少 Java 编译器 (javac.exe)。请安装完整 JDK。";
			}
			return false;
		}

		private static bool PythonHasModule(string pyExe, string moduleName)
		{
			if (string.IsNullOrWhiteSpace(pyExe) || !File.Exists(pyExe)) return false;
			try
			{
				ProcessStartInfo psi = new ProcessStartInfo
				{
					FileName = pyExe,
					Arguments = "-c \"import " + moduleName + "\"",
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true
				};
				using (Process p = Process.Start(psi))
				{
					if (!p.WaitForExit(4000)) { try { p.Kill(); } catch { } return false; }
					return p.ExitCode == 0;
				}
			}
			catch
			{
				return false;
			}
		}

		private static string FindSystemPythonWithModule(string moduleName)
		{
			string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
			string[] parts = pathEnv.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
			for (int i = 0; i < parts.Length; i++)
			{
				try
				{
					string dir = parts[i].Trim().Trim('"');
					if (string.IsNullOrEmpty(dir)) continue;
					if (dir.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0) continue;
					string full = Path.Combine(dir, "python.exe");
					if (File.Exists(full) && PythonHasModule(full, moduleName))
					{
						return full;
					}
				}
				catch
				{
				}
			}
			return null;
		}

		private static string FindCCppCompiler(bool isCpp)
		{
			string exeName = isCpp ? "g++.exe" : "gcc.exe";
			string inPath = FindExecutableInPath(exeName);
			if (!string.IsNullOrEmpty(inPath)) return inPath;
			string[] commonDirs = new string[]
			{
				@"C:\msys64\ucrt64\bin",
				@"C:\msys64\mingw64\bin",
				@"C:\MinGW\bin",
				@"C:\Program Files (x86)\Dev-Cpp\MinGW64\bin"
			};
			for (int i = 0; i < commonDirs.Length; i++)
			{
				string full = Path.Combine(commonDirs[i], exeName);
				if (File.Exists(full)) return full;
			}
			return null;
		}

		private static string FindExecutableInPath(string exeName)
		{
			string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
			string[] parts = pathEnv.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
			for (int i = 0; i < parts.Length; i++)
			{
				try
				{
					string dir = parts[i].Trim().Trim('"');
					if (string.IsNullOrEmpty(dir)) continue;
					string full = Path.Combine(dir, exeName);
					if (File.Exists(full)) return full;
				}
				catch
				{
				}
			}
			return null;
		}

		private void ExecuteProcess(
			string fileName,
			string arguments,
			string workingDir,
			Dictionary<string, string> envVars,
			CodePreviewRequest request,
			PreviewInputMode inputMode,
			int timeoutMs,
			bool isCompileStep,
			CodePreviewResult res,
			Action<string, bool> onChunk,
			CancellationToken ct)
		{
			ct.ThrowIfCancellationRequested();

			StringBuilder stdoutBuf = new StringBuilder();
			StringBuilder stderrBuf = new StringBuilder();
			int capturedUtf8Bytes = 0;
			bool outputCapped = false;
			object outLock = new object();

			ProcessStartInfo psi = new ProcessStartInfo
			{
				FileName = fileName,
				Arguments = arguments ?? "",
				WorkingDirectory = workingDir,
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				RedirectStandardInput = true,
				StandardOutputEncoding = Encoding.UTF8,
				StandardErrorEncoding = Encoding.UTF8
			};
			if (envVars != null)
			{
				foreach (KeyValuePair<string, string> kv in envVars)
				{
					psi.EnvironmentVariables[kv.Key] = kv.Value;
				}
			}

			Process proc = new Process { StartInfo = psi };
			ProcessJob job = new ProcessJob();

			lock (runLock)
			{
				if (disposed) throw new ObjectDisposedException("CodePreviewRunner");
				activeJob = job;
				activeProcess = proc;
				activeStdinClosed = false;
			}

			using (ct.Register(delegate { StopCurrentProcess(); }))
			{
				// .NET 4.0 Process.Start() 内部设置 StandardInput.AutoFlush=true 时，若 Console.InputEncoding 带 BOM 会往管道首部写入 \ufeff
				try
				{
					if (Console.InputEncoding != null && Console.InputEncoding.GetPreamble().Length > 0)
					{
						Console.InputEncoding = new UTF8Encoding(false);
					}
				}
				catch { }
				proc.Start();
				ComputeProfile profile = SystemGuard.DetectCurrentProfile(false);
				ProcessGuardReport guardReport = (request.ProcessGuardHook != null)
					? request.ProcessGuardHook(proc, job, profile)
					: SystemGuard.ApplyProcessGuard(proc, job, profile, true);
				res.GuardReport = guardReport;

				if (request.RequireProcessGuard && !IsGuardAcceptable(guardReport))
				{
					StopCurrentProcess();
					res.Success = false;
					res.EndReason = PreviewEndReason.GuardNotReady;
					res.ExitCode = -1;
					res.Summary = "进程保护未就绪，已中止运行";
					res.Stderr = string.Format(
						"进程作业或 CPU 限额未生效（JobAssigned={0}, CpuCap={1}%, RateApplied={2}, Win32Error={3}）。",
						guardReport != null && guardReport.JobAssigned,
						guardReport != null ? guardReport.RequestedCpuCapPercent : 0,
						guardReport != null && guardReport.CpuRateLimitApplied,
						guardReport != null ? guardReport.LastWin32Error : -1);
					return;
				}

				lock (runLock)
				{
					activeStdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
				}

				Action<StreamReader, StringBuilder, bool> pumpReader = delegate(StreamReader reader, StringBuilder buf, bool isErr)
				{
					char[] chunk = new char[512];
					try
					{
						while (true)
						{
							int n = reader.Read(chunk, 0, chunk.Length);
							if (n <= 0) break;
							string rawChunk = new string(chunk, 0, n);
							string toEmit = null;
							string capNotice = null;
							bool killSpam = false;

							lock (outLock)
							{
								if (outputCapped)
								{
									break;
								}
								int remain = MaxOutputBytes - capturedUtf8Bytes;
								int used;
								bool truncated;
								string allowed = SliceUtf8Prefix(rawChunk, remain, out used, out truncated);
								if (allowed.Length > 0)
								{
									buf.Append(allowed);
									capturedUtf8Bytes += used;
									toEmit = allowed;
								}
								if (truncated)
								{
									outputCapped = true;
									capNotice = "\r\n[输出已超过 262,144 UTF-8 字节上限，已自动终止以防死循环刷屏]\r\n";
									killSpam = true;
								}
							}

							if (!string.IsNullOrEmpty(toEmit) && onChunk != null)
							{
								onChunk(toEmit, isErr);
							}
							if (!string.IsNullOrEmpty(capNotice) && onChunk != null)
							{
								onChunk(capNotice, true);
							}
							if (killSpam)
							{
								StopCurrentProcess();
								break;
							}
						}
					}
					catch
					{
					}
				};

				Task outPump = Task.Run(delegate { pumpReader(proc.StandardOutput, stdoutBuf, false); });
				Task errPump = Task.Run(delegate { pumpReader(proc.StandardError, stderrBuf, true); });

				// 计时从进程实际启动后开始，预置输入在后台写入，避免阻塞计时
				Stopwatch execSw = Stopwatch.StartNew();
				if (inputMode == PreviewInputMode.None || isCompileStep)
				{
					CloseInputStream();
				}
				else
				{
					string initialStdin = request.StdinText;
					bool closeAfterInitial = (inputMode == PreviewInputMode.PresetThenEof);
					Task.Run(delegate
					{
						try
						{
							if (!string.IsNullOrEmpty(initialStdin))
							{
								StreamWriter w = null;
								lock (runLock)
								{
									if (!activeStdinClosed) w = activeStdin;
								}
								if (w != null)
								{
									w.Write(initialStdin);
									if (!initialStdin.EndsWith("\n", StringComparison.Ordinal))
									{
										w.WriteLine();
									}
									w.Flush();
								}
							}
						}
						catch
						{
						}
						finally
						{
							if (closeAfterInitial)
							{
								CloseInputStream();
							}
						}
					});
				}

				bool exited;
				if (timeoutMs > 0)
				{
					int remainWait = Math.Max(50, timeoutMs - (int)execSw.ElapsedMilliseconds);
					exited = proc.WaitForExit(remainWait);
					if (!exited)
					{
						res.TimedOut = true;
						StopCurrentProcess();
					}
				}
				else
				{
					proc.WaitForExit();
					exited = true;
				}

				try { Task.WaitAll(new Task[] { outPump, errPump }, 1500); } catch { }

				int exitCode = -1;
				try { exitCode = proc.ExitCode; } catch { }

				StopCurrentProcess();

				lock (outLock)
				{
					res.Stdout = stdoutBuf.ToString();
					res.Stderr = stderrBuf.ToString();
				}
				res.ExitCode = exitCode;
				if (ct.IsCancellationRequested)
				{
					res.Cancelled = true;
					res.Success = false;
					res.EndReason = PreviewEndReason.UserCancelled;
					res.Summary = "已手动停止";
				}
				else if (outputCapped)
				{
					res.OutputTruncated = true;
					res.TimedOut = false;
					res.Success = false;
					res.EndReason = PreviewEndReason.OutputLimitExceeded;
					res.Summary = "输出超过 256 KB UTF-8 上限已终止";
				}
				else if (res.TimedOut)
				{
					res.Success = false;
					res.EndReason = PreviewEndReason.TimedOut;
					res.Summary = string.Format("{0}超时（超过 {1} 秒已自动终止）", isCompileStep ? "编译" : "运行", Math.Max(1, timeoutMs / 1000));
					res.Stderr = (res.Stderr + "\r\n" + res.Summary).Trim();
				}
				else
				{
					res.Success = (exitCode == 0);
					res.EndReason = res.Success ? PreviewEndReason.Completed : (isCompileStep ? PreviewEndReason.CompileError : PreviewEndReason.RuntimeError);
					res.Summary = res.Success ? "运行完成 (ExitCode=0)" : ("运行结束，退出码 " + exitCode);
				}
			}
		}

		internal static bool IsGuardAcceptable(ProcessGuardReport report)
		{
			if (report == null) return false;
			if (!report.JobAssigned) return false;
			if (report.RequestedCpuCapPercent > 0 && !report.CpuRateLimitApplied) return false;
			return true;
		}

		internal bool RetryPendingCleanup()
		{
			TryCleanupOldRunDirs(null);
			try
			{
				if (Directory.Exists(sandboxDir))
				{
					Directory.Delete(sandboxDir, true);
				}
			}
			catch
			{
			}
			return !HasPendingCleanup;
		}

		internal sealed class CompileRequest
		{
			public string OutputExePath;
			public List<string> SourceFiles = new List<string>();
			public List<string> References = new List<string>();
			public bool WinExe = true;
			public int TimeoutMs = 25000;
		}

		internal sealed class CompileResult
		{
			public bool Success;
			public int ExitCode;
			public long ElapsedMs;
			public string CompilerPath;
			public string OutputExePath;
			public string Diagnostics;
		}

		/// <summary>
		/// 仅编译受控 C# 源码为独立 EXE（固定 UTF-8 代码页 /codepage:65001），严禁启动或执行生成的用户程序。
		/// </summary>
		internal static CompileResult CompileCSharpOnly(CompileRequest request, CancellationToken token)
		{
			CompileResult res = new CompileResult();
			if (request == null || string.IsNullOrWhiteSpace(request.OutputExePath) || request.SourceFiles == null || request.SourceFiles.Count == 0)
			{
				res.Diagnostics = "编译参数不完整：缺少源码列表或输出路径";
				return res;
			}
			string csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
			if (!File.Exists(csc))
			{
				csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework\v4.0.30319\csc.exe");
			}
			if (!File.Exists(csc))
			{
				res.Diagnostics = "未找到系统内置 .NET Framework 4.0 csc.exe，无法编译独立 EXE（仍可导出完整 C# 源码）";
				return res;
			}
			res.CompilerPath = csc;
			res.OutputExePath = request.OutputExePath;

			string outDir = Path.GetDirectoryName(Path.GetFullPath(request.OutputExePath));
			if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
			{
				Directory.CreateDirectory(outDir);
			}
			if (File.Exists(request.OutputExePath))
			{
				try { File.Delete(request.OutputExePath); } catch { }
			}

			StringBuilder args = new StringBuilder();
			args.Append("/nologo /utf8output /codepage:65001 /platform:anycpu /optimize+ ");
			args.Append(request.WinExe ? "/target:winexe " : "/target:exe ");
			args.Append("\"/out:").Append(request.OutputExePath).Append("\" ");
			List<string> refs = (request.References != null && request.References.Count > 0)
				? request.References
				: new List<string> { "System.dll", "System.Core.dll", "System.Drawing.dll", "System.Windows.Forms.dll", "System.Data.dll", "System.Xml.dll" };
			for (int i = 0; i < refs.Count; i++)
			{
				args.Append("\"/reference:").Append(refs[i]).Append("\" ");
			}
			for (int i = 0; i < request.SourceFiles.Count; i++)
			{
				args.Append("\"").Append(request.SourceFiles[i]).Append("\" ");
			}

			Stopwatch sw = Stopwatch.StartNew();
			StringBuilder outputBuf = new StringBuilder();
			try
			{
				ProcessStartInfo psi = new ProcessStartInfo
				{
					FileName = csc,
					Arguments = args.ToString().Trim(),
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					StandardOutputEncoding = Encoding.UTF8,
					StandardErrorEncoding = Encoding.UTF8
				};
				using (Process p = new Process { StartInfo = psi })
				{
					p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
					{
						if (e.Data != null) lock (outputBuf) outputBuf.AppendLine(e.Data);
					};
					p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
					{
						if (e.Data != null) lock (outputBuf) outputBuf.AppendLine(e.Data);
					};
					p.Start();
					p.BeginOutputReadLine();
					p.BeginErrorReadLine();

					int waited = 0;
					int timeout = Math.Max(5000, request.TimeoutMs);
					while (!p.HasExited)
					{
						if (token.IsCancellationRequested || waited >= timeout)
						{
							try { p.Kill(); } catch { }
							res.Success = false;
							res.ElapsedMs = sw.ElapsedMilliseconds;
							res.Diagnostics = token.IsCancellationRequested ? "编译已取消" : "编译超时";
							try { if (File.Exists(request.OutputExePath)) File.Delete(request.OutputExePath); } catch { }
							return res;
						}
						Thread.Sleep(50);
						waited += 50;
					}
					p.WaitForExit();
					res.ExitCode = p.ExitCode;
					res.ElapsedMs = sw.ElapsedMilliseconds;
					lock (outputBuf) res.Diagnostics = outputBuf.ToString().Trim();
					res.Success = (p.ExitCode == 0 && File.Exists(request.OutputExePath));
					if (!res.Success)
					{
						try { if (File.Exists(request.OutputExePath)) File.Delete(request.OutputExePath); } catch { }
					}
				}
			}
			catch (Exception ex)
			{
				res.Success = false;
				res.ElapsedMs = sw.ElapsedMilliseconds;
				res.Diagnostics = "编译异常：" + ex.Message;
			}
			return res;
		}

		public void Dispose()
		{
			if (disposed) return;
			disposed = true;
			StopCurrentProcess();
			TryCleanupOldRunDirs(null);
			try
			{
				if (Directory.Exists(sandboxDir))
				{
					Directory.Delete(sandboxDir, true);
				}
			}
			catch
			{
			}
		}
	}
}
