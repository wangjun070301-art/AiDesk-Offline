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

	internal sealed class CodePreviewRequest
	{
		public string RawLanguage;
		public string Code;
		public string StdinText;
		public int ConsoleTimeoutMs = 15000;
	}

	internal sealed class CodePreviewResult
	{
		public PreviewLanguage Language;
		public PreviewRenderKind RenderKind;
		public bool Success;
		public bool TimedOut;
		public bool Cancelled;
		public int ExitCode;
		public long ElapsedMs;
		public string Summary;
		public string Stdout;
		public string Stderr;
		public string HtmlFilePath;
		public List<string> ImagePaths = new List<string>();
		public List<ErrorLocation> ErrorLocations = new List<ErrorLocation>();
	}

	/// <summary>
	/// 独立、无全局可变状态的多语言代码沙箱预览引擎（v4.3.0）：
	/// 每个实例独享临时沙箱目录、ProcessJob 与输出上限，关窗或 Dispose 即彻底回收整棵进程树并清理临时文件。
	/// </summary>
	internal sealed class CodePreviewRunner : IDisposable
	{
		private const int MaxOutputBytes = 256 * 1024;

		private readonly string appRoot;
		private readonly object runLock = new object();
		private readonly string sandboxDir;
		private ProcessJob activeJob;
		private Process activeProcess;
		private StreamWriter activeStdin;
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

		public static bool IsPreviewSupported(string fenceLanguage, string code)
		{
			return NormalizeLanguage(fenceLanguage, code) != PreviewLanguage.Unknown;
		}

		public static PreviewLanguage NormalizeLanguage(string fenceLanguage, string code)
		{
			string l = (fenceLanguage ?? "").Trim().ToLowerInvariant();
			if (l == "python" || l == "py" || l == "python3") return PreviewLanguage.Python;
			if (l == "csharp" || l == "cs" || l == "c#" || l == "dotnet") return PreviewLanguage.CSharp;
			if (l == "java") return PreviewLanguage.Java;
			if (l == "html" || l == "htm" || l == "svg" || l == "xhtml") return PreviewLanguage.Html;
			if (l == "cpp" || l == "c++" || l == "cxx" || l == "cc") return PreviewLanguage.Cpp;
			if (l == "c") return PreviewLanguage.C;

			// 未标注语言时根据源码特征做保守推断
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
				default: baseName = "代码"; break;
			}
			switch (kind)
			{
				case PreviewRenderKind.Gui: return baseName + " · 桌面窗口";
				case PreviewRenderKind.Chart: return baseName + " · 图表预览";
				case PreviewRenderKind.Web: return baseName + " · 网页渲染";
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

		/// <summary>
		/// 静态扫描明显高危系统/删除/外部进程调用语句，命中后由 UI 弹窗请用户二次确认。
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
				Match m2 = Regex.Match(code, @"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)\b");
				if (m2.Success) return m2.Groups[1].Value;
			}
			return "Main";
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
		/// 向正在运行的交互式控制台进程实时发送一行输入（不关闭 stdin，支持 while(true) 多轮连续交互）。
		/// </summary>
		public bool SendInputLine(string line)
		{
			lock (runLock)
			{
				if (activeStdin == null || activeProcess == null || activeProcess.HasExited)
				{
					return false;
				}
				try
				{
					activeStdin.WriteLine(line ?? "");
					activeStdin.Flush();
					return true;
				}
				catch
				{
					return false;
				}
			}
		}

		public void CloseInputStream()
		{
			lock (runLock)
			{
				try
				{
					if (activeStdin != null)
					{
						activeStdin.Close();
						activeStdin = null;
					}
				}
				catch
				{
				}
			}
		}

		public void StopCurrentProcess()
		{
			lock (runLock)
			{
				try
				{
					if (activeStdin != null)
					{
						activeStdin.Close();
						activeStdin = null;
					}
				}
				catch
				{
				}
				try
				{
					if (activeProcess != null && !activeProcess.HasExited)
					{
						activeProcess.Kill();
					}
				}
				catch
				{
				}
				try
				{
					if (activeJob != null)
					{
						activeJob.Dispose();
						activeJob = null;
					}
				}
				catch
				{
				}
				try
				{
					if (activeProcess != null)
					{
						activeProcess.Dispose();
						activeProcess = null;
					}
				}
				catch
				{
				}
			}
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
			Stopwatch sw = Stopwatch.StartNew();
			PreviewLanguage lang = NormalizeLanguage(request.RawLanguage, request.Code);
			PreviewRenderKind kind = DetectRenderKind(lang, request.Code);
			CodePreviewResult res = new CodePreviewResult
			{
				Language = lang,
				RenderKind = kind
			};

			if (lang == PreviewLanguage.Unknown)
			{
				res.Success = false;
				res.Summary = "当前代码块暂不支持内置运行预览。";
				res.Stderr = res.Summary;
				return res;
			}

			StopCurrentProcess();
			PrepareCleanSandbox();

			try
			{
				if (lang == PreviewLanguage.Html)
				{
					bool isSvg = string.Equals((request.RawLanguage ?? "").Trim(), "svg", StringComparison.OrdinalIgnoreCase);
					string htmlPath = Path.Combine(sandboxDir, "preview.html");
					File.WriteAllText(htmlPath, BuildHtmlPreviewDocument(request.Code, isSvg), new UTF8Encoding(false));
					res.HtmlFilePath = htmlPath;
					res.Success = true;
					res.ExitCode = 0;
					res.ElapsedMs = sw.ElapsedMilliseconds;
					res.Summary = "网页预览已就绪";
					return res;
				}

				if (lang == PreviewLanguage.Python)
				{
					RunPython(request, res, onOutputChunk, ct);
				}
				else if (lang == PreviewLanguage.CSharp)
				{
					RunCSharp(request, res, onOutputChunk, ct);
				}
				else if (lang == PreviewLanguage.Java)
				{
					RunJava(request, res, onOutputChunk, ct);
				}
				else if (lang == PreviewLanguage.Cpp || lang == PreviewLanguage.C)
				{
					RunCCpp(request, res, onOutputChunk, ct, lang == PreviewLanguage.Cpp);
				}
			}
			catch (OperationCanceledException)
			{
				res.Cancelled = true;
				res.Success = false;
				res.Summary = "已手动停止运行";
			}
			catch (Exception ex)
			{
				res.Success = false;
				res.Stderr = string.IsNullOrEmpty(res.Stderr) ? ex.Message : (res.Stderr + "\r\n" + ex.Message);
				res.Summary = "运行异常：" + ex.Message;
			}
			finally
			{
				sw.Stop();
				res.ElapsedMs = sw.ElapsedMilliseconds;
				if (!string.IsNullOrWhiteSpace(res.Stderr))
				{
					res.ErrorLocations = CodeAgent.ParseErrorLocations(res.Stderr);
				}
			}
			return res;
		}

		private void PrepareCleanSandbox()
		{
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
			Directory.CreateDirectory(sandboxDir);
		}

		private void RunPython(CodePreviewRequest request, CodePreviewResult res, Action<string, bool> onChunk, CancellationToken ct)
		{
			string pyExe = CodeAgent.FindBundledPython(appRoot);
			if (string.IsNullOrEmpty(pyExe))
			{
				pyExe = FindExecutableInPath("python.exe");
			}
			if (string.IsNullOrEmpty(pyExe))
			{
				res.Success = false;
				res.Stderr = "未找到 Python 解释器（runtime\\mineru\\python\\python.exe 或系统 PATH）。";
				res.Summary = "缺少 Python 环境";
				return;
			}

			string scriptPath = Path.Combine(sandboxDir, "preview_main.py");
			string chartDir = Path.Combine(sandboxDir, "_charts");
			string codeToWrite = request.Code ?? "";

			if (res.RenderKind == PreviewRenderKind.Chart)
			{
				Directory.CreateDirectory(chartDir);
				string escapedChartDir = chartDir.Replace("\\", "\\\\");
				string hook =
					"# -*- coding: utf-8 -*-\n" +
					"import os as _ad_os\n" +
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
					"except Exception:\n" +
					"    pass\n";
				codeToWrite = hook + "\n" + codeToWrite;
			}

			File.WriteAllText(scriptPath, codeToWrite, new UTF8Encoding(false));
			Dictionary<string, string> env = new Dictionary<string, string>
			{
				{ "PYTHONIOENCODING", "utf-8" },
				{ "PYTHONUTF8", "1" },
				{ "PYTHONDONTWRITEBYTECODE", "1" }
			};

			bool interactive = IsInteractiveConsoleCode(PreviewLanguage.Python, request.Code) && string.IsNullOrEmpty(request.StdinText);
			int timeoutMs = (res.RenderKind == PreviewRenderKind.Gui || interactive) ? 0 : Math.Max(3000, request.ConsoleTimeoutMs);
			ExecuteProcess(pyExe, "-u -B \"" + scriptPath + "\"", sandboxDir, env, request.StdinText, timeoutMs, interactive, res, onChunk, ct);

			if (res.RenderKind == PreviewRenderKind.Chart && Directory.Exists(chartDir))
			{
				string[] imgs = Directory.GetFiles(chartDir, "*.png");
				Array.Sort(imgs, StringComparer.OrdinalIgnoreCase);
				res.ImagePaths.AddRange(imgs);
			}
			// 若代码用 PIL / OpenCV 保存了 png/jpg 到沙箱根目录，也自动拾取展示
			foreach (string f in Directory.GetFiles(sandboxDir))
			{
				string ext = (Path.GetExtension(f) ?? "").ToLowerInvariant();
				if ((ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp") && !res.ImagePaths.Contains(f))
				{
					res.ImagePaths.Add(f);
				}
			}
			if (res.ImagePaths.Count > 0 && res.RenderKind == PreviewRenderKind.Console)
			{
				res.RenderKind = PreviewRenderKind.Chart;
			}
		}

		private void RunCSharp(CodePreviewRequest request, CodePreviewResult res, Action<string, bool> onChunk, CancellationToken ct)
		{
			string csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
			if (!File.Exists(csc))
			{
				csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework\v4.0.30319\csc.exe");
			}
			if (!File.Exists(csc))
			{
				res.Success = false;
				res.Stderr = "未找到系统内置的 .NET Framework csc.exe 编译器。";
				res.Summary = "缺少 C# 编译器";
				return;
			}

			string csPath = Path.Combine(sandboxDir, "Program.cs");
			string exePath = Path.Combine(sandboxDir, "PreviewApp.exe");
			File.WriteAllText(csPath, request.Code ?? "", new UTF8Encoding(false));

			bool isGui = (res.RenderKind == PreviewRenderKind.Gui);
			string target = isGui ? "winexe" : "exe";
			string cscArgs = string.Format(
				"/nologo /utf8output /target:{0} /out:\"{1}\" /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Data.dll /reference:System.Xml.dll \"{2}\"",
				target, exePath, csPath);

			CodePreviewResult compileRes = new CodePreviewResult { Language = PreviewLanguage.CSharp, RenderKind = PreviewRenderKind.Console };
			ExecuteProcess(csc, cscArgs, sandboxDir, null, null, 20000, false, compileRes, null, ct);

			if (!compileRes.Success || !File.Exists(exePath))
			{
				// 若系统装有 dotnet CLI，则对现代 C# 语法自动尝试 dotnet 回退
				string dotnetExe = FindExecutableInPath("dotnet.exe");
				if (!string.IsNullOrEmpty(dotnetExe))
				{
					if (TryRunCSharpWithDotnet(dotnetExe, request, res, onChunk, ct))
					{
						return;
					}
				}
				res.Success = false;
				res.ExitCode = compileRes.ExitCode;
				res.Stderr = string.IsNullOrWhiteSpace(compileRes.Stderr) ? compileRes.Stdout : compileRes.Stderr;
				res.Summary = "C# 编译失败（提示：系统内置 csc.exe 支持 C# 5.0 / .NET 4.x 语法）";
				if (onChunk != null && !string.IsNullOrEmpty(res.Stderr)) onChunk(res.Stderr, true);
				return;
			}

			bool interactive = !isGui && IsInteractiveConsoleCode(PreviewLanguage.CSharp, request.Code) && string.IsNullOrEmpty(request.StdinText);
			if (onChunk != null)
			{
				if (isGui) onChunk("[编译成功] 正在启动 C# WinForms 桌面窗口（关闭窗口或点击“停止”结束）...\r\n", false);
				else if (interactive) onChunk("[编译成功] 交互模式已启动：请在下方输入框输入内容并按回车发送，点击“停止”可结束程序。\r\n", false);
				else onChunk("[编译成功] 开始运行程序...\r\n", false);
			}
			int timeoutMs = (isGui || interactive) ? 0 : Math.Max(3000, request.ConsoleTimeoutMs);
			ExecuteProcess(exePath, "", sandboxDir, null, request.StdinText, timeoutMs, interactive, res, onChunk, ct);
		}

		private bool TryRunCSharpWithDotnet(string dotnetExe, CodePreviewRequest request, CodePreviewResult res, Action<string, bool> onChunk, CancellationToken ct)
		{
			try
			{
				string projDir = Path.Combine(sandboxDir, "_dotnet");
				Directory.CreateDirectory(projDir);
				bool isGui = (res.RenderKind == PreviewRenderKind.Gui);
				string csproj = isGui
					? "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>WinExe</OutputType><TargetFramework>net8.0-windows</TargetFramework><UseWindowsForms>true</UseWindowsForms><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>"
					: "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>";
				File.WriteAllText(Path.Combine(projDir, "Preview.csproj"), csproj, new UTF8Encoding(false));
				File.WriteAllText(Path.Combine(projDir, "Program.cs"), request.Code ?? "", new UTF8Encoding(false));
				bool interactive = !isGui && IsInteractiveConsoleCode(PreviewLanguage.CSharp, request.Code) && string.IsNullOrEmpty(request.StdinText);
				int timeoutMs = (isGui || interactive) ? 0 : Math.Max(15000, request.ConsoleTimeoutMs + 10000);
				ExecuteProcess(dotnetExe, "run --nologo", projDir, null, request.StdinText, timeoutMs, interactive, res, onChunk, ct);
				return res.Success || !string.IsNullOrWhiteSpace(res.Stdout);
			}
			catch
			{
				return false;
			}
		}

		private void RunJava(CodePreviewRequest request, CodePreviewResult res, Action<string, bool> onChunk, CancellationToken ct)
		{
			string javac;
			string javaExe;
			if (!TryLocateJdk(out javac, out javaExe))
			{
				res.Success = false;
				res.Stderr = "未检测到本机 JDK（javac / java）。\r\n如需离线运行 Java 预览，请在电脑安装 JDK，或将绿色版 OpenJDK 放入程序目录的 runtime\\java\\ 文件夹中。";
				res.Summary = "未检测到 JDK 环境";
				if (onChunk != null) onChunk(res.Stderr, true);
				return;
			}

			string className = ExtractJavaPublicClassName(request.Code);
			string javaFile = Path.Combine(sandboxDir, className + ".java");
			File.WriteAllText(javaFile, request.Code ?? "", new UTF8Encoding(false));

			CodePreviewResult compileRes = new CodePreviewResult { Language = PreviewLanguage.Java, RenderKind = PreviewRenderKind.Console };
			ExecuteProcess(javac, "-encoding UTF-8 \"" + javaFile + "\"", sandboxDir, null, null, 20000, false, compileRes, null, ct);
			if (!compileRes.Success)
			{
				res.Success = false;
				res.ExitCode = compileRes.ExitCode;
				res.Stderr = string.IsNullOrWhiteSpace(compileRes.Stderr) ? compileRes.Stdout : compileRes.Stderr;
				res.Summary = "Java 编译失败";
				if (onChunk != null && !string.IsNullOrEmpty(res.Stderr)) onChunk(res.Stderr, true);
				return;
			}

			bool isGui = (res.RenderKind == PreviewRenderKind.Gui);
			bool interactive = !isGui && IsInteractiveConsoleCode(PreviewLanguage.Java, request.Code) && string.IsNullOrEmpty(request.StdinText);
			if (onChunk != null)
			{
				if (isGui) onChunk("[编译成功] 正在启动 Java Swing/AWT 窗口...\r\n", false);
				else if (interactive) onChunk("[编译成功] 交互模式已启动：请在下方输入框输入内容并按回车发送。\r\n", false);
				else onChunk("[编译成功] 开始运行 " + className + "...\r\n", false);
			}
			int timeoutMs = (isGui || interactive) ? 0 : Math.Max(3000, request.ConsoleTimeoutMs);
			ExecuteProcess(javaExe, "-Dfile.encoding=UTF-8 -cp \"" + sandboxDir + "\" " + className, sandboxDir, null, request.StdinText, timeoutMs, interactive, res, onChunk, ct);
		}

		private void RunCCpp(CodePreviewRequest request, CodePreviewResult res, Action<string, bool> onChunk, CancellationToken ct, bool isCpp)
		{
			string compiler = FindExecutableInPath(isCpp ? "g++.exe" : "gcc.exe");
			if (string.IsNullOrEmpty(compiler))
			{
				res.Success = false;
				res.Stderr = "未检测到本机 " + (isCpp ? "g++" : "gcc") + " 编译器（如 MinGW / Dev-C++）。";
				res.Summary = "缺少 C/C++ 编译器";
				if (onChunk != null) onChunk(res.Stderr, true);
				return;
			}

			string srcPath = Path.Combine(sandboxDir, isCpp ? "main.cpp" : "main.c");
			string exePath = Path.Combine(sandboxDir, "preview_c.exe");
			File.WriteAllText(srcPath, request.Code ?? "", new UTF8Encoding(false));

			CodePreviewResult compileRes = new CodePreviewResult { Language = res.Language, RenderKind = PreviewRenderKind.Console };
			ExecuteProcess(compiler, "\"" + srcPath + "\" -o \"" + exePath + "\"", sandboxDir, null, null, 20000, false, compileRes, null, ct);
			if (!compileRes.Success || !File.Exists(exePath))
			{
				res.Success = false;
				res.ExitCode = compileRes.ExitCode;
				res.Stderr = string.IsNullOrWhiteSpace(compileRes.Stderr) ? compileRes.Stdout : compileRes.Stderr;
				res.Summary = (isCpp ? "C++" : "C") + " 编译失败";
				if (onChunk != null && !string.IsNullOrEmpty(res.Stderr)) onChunk(res.Stderr, true);
				return;
			}

			bool interactive = IsInteractiveConsoleCode(res.Language, request.Code) && string.IsNullOrEmpty(request.StdinText);
			int timeoutMs = interactive ? 0 : Math.Max(3000, request.ConsoleTimeoutMs);
			ExecuteProcess(exePath, "", sandboxDir, null, request.StdinText, timeoutMs, interactive, res, onChunk, ct);
		}

		private bool TryLocateJdk(out string javac, out string javaExe)
		{
			javac = null;
			javaExe = null;
			List<string> binCandidates = new List<string>();
			if (!string.IsNullOrWhiteSpace(appRoot))
			{
				binCandidates.Add(Path.Combine(appRoot, "runtime", "java", "bin"));
			}
			string javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
			if (!string.IsNullOrWhiteSpace(javaHome))
			{
				binCandidates.Add(Path.Combine(javaHome.Trim('"'), "bin"));
			}
			foreach (string dir in binCandidates)
			{
				string jc = Path.Combine(dir, "javac.exe");
				string jv = Path.Combine(dir, "java.exe");
				if (File.Exists(jc) && File.Exists(jv))
				{
					javac = jc;
					javaExe = jv;
					return true;
				}
			}
			string pathJavac = FindExecutableInPath("javac.exe");
			string pathJava = FindExecutableInPath("java.exe");
			if (!string.IsNullOrEmpty(pathJavac) && !string.IsNullOrEmpty(pathJava))
			{
				javac = pathJavac;
				javaExe = pathJava;
				return true;
			}
			return false;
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
			string stdinText,
			int timeoutMs,
			bool keepStdinOpen,
			CodePreviewResult res,
			Action<string, bool> onChunk,
			CancellationToken ct)
		{
			ct.ThrowIfCancellationRequested();

			StringBuilder stdoutBuf = new StringBuilder();
			StringBuilder stderrBuf = new StringBuilder();
			int capturedBytes = 0;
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
			}

			using (ct.Register(delegate { StopCurrentProcess(); }))
			{
				proc.Start();
				ComputeProfile profile = SystemGuard.DetectCurrentProfile(false);
				SystemGuard.ApplyProcessGuard(proc, job, profile, true);

				lock (runLock)
				{
					activeStdin = proc.StandardInput;
				}

				// 使用字符流分块实时读取（即使 Console.Write / input() 不带换行也能 1ms 内实时显示提示语！）
				Action<StreamReader, StringBuilder, bool> pumpReader = delegate(StreamReader reader, StringBuilder buf, bool isErr)
				{
					char[] chunk = new char[512];
					try
					{
						while (true)
						{
							int n = reader.Read(chunk, 0, chunk.Length);
							if (n <= 0) break;
							string s = new string(chunk, 0, n);
							bool emit = false;
							bool killSpam = false;
							lock (outLock)
							{
								if (capturedBytes < MaxOutputBytes)
								{
									buf.Append(s);
									capturedBytes += n * 2;
									emit = true;
								}
								else if (!outputCapped)
								{
									outputCapped = true;
									s = "\r\n[输出已达 256KB 上限，检测到疑似死循环刷屏，已自动终止]\r\n";
									buf.Append(s);
									emit = true;
									killSpam = true;
								}
							}
							if (emit && onChunk != null) onChunk(s, isErr);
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

				try
				{
					if (!string.IsNullOrEmpty(stdinText))
					{
						proc.StandardInput.Write(stdinText);
						if (!stdinText.EndsWith("\n", StringComparison.Ordinal))
						{
							proc.StandardInput.WriteLine();
						}
						proc.StandardInput.Flush();
					}
					if (!keepStdinOpen)
					{
						CloseInputStream();
					}
				}
				catch
				{
				}

				bool exited;
				if (timeoutMs > 0)
				{
					exited = proc.WaitForExit(timeoutMs);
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
					res.Summary = "已手动停止";
				}
				else if (outputCapped)
				{
					res.TimedOut = true;
					res.Success = false;
					res.Summary = "输出超 256KB 上限已自动熔断（疑似死循环）";
				}
				else if (res.TimedOut)
				{
					res.Success = false;
					res.Summary = string.Format("运行超时（超过 {0} 秒已自动终止，防止死循环卡死）", timeoutMs / 1000);
					res.Stderr = (res.Stderr + "\r\n" + res.Summary).Trim();
				}
				else
				{
					res.Success = (exitCode == 0);
					res.Summary = res.Success ? "运行完成 (ExitCode=0)" : ("运行结束，退出码 " + exitCode);
				}
			}
		}

		public void Dispose()
		{
			if (disposed) return;
			disposed = true;
			StopCurrentProcess();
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
