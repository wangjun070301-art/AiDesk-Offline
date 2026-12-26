using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Packaging;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Xml;

namespace AiDesk
{
	internal static class MinerU
	{
		private const string CacheVersion = "v7";
		private const string BootstrapMarker = "# AIDESK_OCR_ENGINE_V42";

		private static readonly HttpClient SharedOcrHttp = new HttpClient(new HttpClientHandler { UseProxy = false })
		{
			Timeout = TimeSpan.FromSeconds(120)
		};

		private static readonly object OcrServerLock = new object();
		private static Process ocrServerProcess;
		private static bool ocrServerReady;
		private static ProcessJob ocrServerJob;
		private static int ocrServerPort;
		private static string ocrServerToken;

		/// <summary>
		/// 热更新自同步：若本地 runtime\mineru\offline_bootstrap.py 为旧版，自动用内嵌 v2.7 高速版覆写。
		/// </summary>
		internal static void EnsureBootstrapUpToDate(string root)
		{
			try
			{
				string runtimeDir = Path.Combine(root, "runtime", "mineru");
				if (!Directory.Exists(runtimeDir)) return;
				string target = Path.Combine(runtimeDir, "offline_bootstrap.py");
				if (File.Exists(target))
				{
					string head = File.ReadAllText(target, Encoding.UTF8);
					if (head.IndexOf(BootstrapMarker, StringComparison.Ordinal) >= 0)
					{
						return;
					}
				}
				using (Stream resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AiDesk.offline_bootstrap.py"))
				{
					if (resStream == null) return;
					using (StreamReader sr = new StreamReader(resStream, Encoding.UTF8))
					{
						string latestScript = sr.ReadToEnd();
						if (!string.IsNullOrWhiteSpace(latestScript))
						{
							File.WriteAllText(target, latestScript, new UTF8Encoding(false));
						}
					}
				}
			}
			catch
			{
			}
		}

		/// <summary>
		/// 后台静默预热常驻 OCR + 页级混合 PDF 微服，支持取消令牌以便前台提问立即让路。
		/// </summary>
		public static void PrewarmOcrServerInBackground(string root)
		{
			Task unused = PrewarmOcrServerAsync(root, CancellationToken.None);
		}

		internal static Task PrewarmOcrServerAsync(string root, CancellationToken token)
		{
			if (!Available(root) || token.IsCancellationRequested)
			{
				return Task.FromResult(false);
			}
			return Task.Run(delegate
			{
				try
				{
					int port;
					string auth;
					EnsureOcrServerRunning(root, token, out port, out auth);
				}
				catch
				{
				}
			}, token);
		}

		public static bool Available(string root)
		{
			if (File.Exists(Path.Combine(root, "runtime", "mineru", "python", "python.exe")))
			{
				return Directory.Exists(Path.Combine(root, "runtime", "mineru", "models", "models", "OCR", "paddleocr_torch"));
			}
			return false;
		}

		public static void Shutdown()
		{
			lock (OcrServerLock)
			{
				try
				{
					if (ocrServerProcess != null && !ocrServerProcess.HasExited)
					{
						ocrServerProcess.Kill();
						ocrServerProcess.WaitForExit(3000);
					}
				}
				catch
				{
				}
				finally
				{
					if (ocrServerProcess != null)
					{
						ocrServerProcess.Dispose();
						ocrServerProcess = null;
					}
					if (ocrServerJob != null)
					{
						ocrServerJob.Dispose();
						ocrServerJob = null;
					}
				}
			}
		}

		public static string ConvertToMarkdown(string root, string path, CancellationToken token)
		{
			if (!File.Exists(path))
			{
				throw new FileNotFoundException("待识别的文件不存在。", path);
			}
			if (new FileInfo(path).Length > 52428800)
			{
				throw new InvalidOperationException("单个图片或 PDF 不能超过 50MB。");
			}

			string extension = (Path.GetExtension(path) ?? "").ToLowerInvariant();
			string cacheKey = ComputeFileHash(path);
			string cached = TryReadCache(root, cacheKey);
			if (!string.IsNullOrEmpty(cached))
			{
				return cached;
			}

			// 快路径 1：.docx 原生 OpenXML 毫秒级提取（含大插图时自动并发走常驻 OCR，彻底绕开 60 秒 LibreOffice）
			if (extension == ".docx")
			{
				string indexedDocx = OfficeSuite.ReadDocxIndexed(path);
				string embeddedImgOcr = TryOcrPackageEmbeddedImages(root, path, "/word/media/", token);
				if (!string.IsNullOrWhiteSpace(indexedDocx) || !string.IsNullOrWhiteSpace(embeddedImgOcr))
				{
					string combined = (indexedDocx ?? "").Trim();
					if (!string.IsNullOrWhiteSpace(embeddedImgOcr))
					{
						combined = (combined.Length > 0 ? (combined + "\r\n\r\n") : "") + embeddedImgOcr;
					}
					TryWriteCache(root, cacheKey, combined);
					return combined;
				}
				string fastDocx = TryExtractDocxFast(path);
				if (!string.IsNullOrWhiteSpace(fastDocx))
				{
					TryWriteCache(root, cacheKey, fastDocx);
					return fastDocx;
				}
			}

			// 快路径 1.5：Excel (.xlsx/.xls) 与 PowerPoint (.pptx/.ppt) 直接走 OfficeSuite 解析（PPTX 同步识别嵌入插图）
			if (extension == ".xlsx" || extension == ".xls" || extension == ".pptx" || extension == ".ppt")
			{
				string officeMd = "";
				try { officeMd = OfficeSuite.ExtractToMarkdown(root, path, token); } catch { }
				string pptImgOcr = (extension == ".pptx") ? TryOcrPackageEmbeddedImages(root, path, "/ppt/media/", token) : null;
				if (!string.IsNullOrWhiteSpace(officeMd) || !string.IsNullOrWhiteSpace(pptImgOcr))
				{
					string combined = (officeMd ?? "").Trim();
					if (!string.IsNullOrWhiteSpace(pptImgOcr))
					{
						combined = (combined.Length > 0 ? (combined + "\r\n\r\n") : "") + pptImgOcr;
					}
					TryWriteCache(root, cacheKey, combined);
					return combined;
				}
			}

			// 快路径 2：图片优先走常驻轻量 PaddleOCR 微服（内置 EXIF 扶正 + 1600px 智能缩放 + CLAHE + 双栏分栏）
			if (IsImageExtension(extension) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AIDESK_FORCE_MINERU")))
			{
				string fastImg = TryOcrViaResidentServer(root, path, token);
				if (!string.IsNullOrWhiteSpace(fastImg))
				{
					TryWriteCache(root, cacheKey, fastImg);
					return fastImg;
				}
			}

			// 快路径 2.5：PDF 走常驻微服“页级混合路由”（电子文字页 2ms/页直提，纯扫描页 150DPI 走内存常驻 OCR）
			if (extension == ".pdf" && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AIDESK_FORCE_MINERU")))
			{
				string fastPdf = TryExtractPdfViaResidentServer(root, path, token);
				if (!string.IsNullOrWhiteSpace(fastPdf))
				{
					TryWriteCache(root, cacheKey, fastPdf);
					return fastPdf;
				}
			}

			string runtimeDir = Path.Combine(root, "runtime", "mineru");
			string pythonExe = Path.Combine(runtimeDir, "python", "python.exe");
			string modelsDir = Path.Combine(runtimeDir, "models");
			if (!File.Exists(pythonExe) || !Directory.Exists(modelsDir))
			{
				throw new InvalidOperationException("MinerU 运行环境不完整，请保留整个 runtime 目录。");
			}
			string workDir = Path.Combine(root, "data", "mineru", Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(workDir);
			string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(path);
			try
			{
				if (extension == ".docx" || extension == ".doc")
				{
					path = ConvertWord(root, path, workDir, token);
				}
				else if (!IsImageOrPdf(extension))
				{
					throw new InvalidOperationException("MinerU 仅处理图片、PDF 和 Word 文档。");
				}
				else if (extension != ".pdf")
				{
					// CPU OCR 极速减负：超大 4K 截图等比缩放到长边 <= 1600px，像素量减少 75%，提速 3-4 倍且保持清晰文字
					path = PrepareOptimizedImageForOcr(path, workDir, 1600);
				}
				string ftLangDir = ResolveLanguageModelDir(runtimeDir);
				string mineruConfigPath = Path.Combine(workDir, "mineru.json");
				File.WriteAllText(mineruConfigPath, new JavaScriptSerializer().Serialize(new Dictionary<string, object> {
				{
					"models-dir",
					new Dictionary<string, object> { { "pipeline", modelsDir } }
				} }), new UTF8Encoding(false));
				ProcessStartInfo startInfo = new ProcessStartInfo();
				startInfo.FileName = pythonExe;
				startInfo.Arguments = Quote(Path.Combine(runtimeDir, "offline_bootstrap.py")) + " -p " + Quote(path) + " -o " + Quote(workDir) + " -b pipeline -d cpu --source local -l ch --f_draw_layout_bbox false --f_draw_span_bbox false --f_dump_orig_pdf false --f_dump_middle_json false --f_dump_model_output false --f_dump_content_list false";
				ConfigurePythonEnv(startInfo, runtimeDir, workDir, ftLangDir, mineruConfigPath);
				using (ProcessJob job = new ProcessJob())
				{
					Process process = Process.Start(startInfo);
					try
					{
						if (process == null)
						{
							throw new InvalidOperationException("MinerU 启动失败。");
						}
						SystemGuard.ApplyProcessGuard(process, job, SystemGuard.DetectCurrentProfile(false), true);
						Task<string> stderrTask = process.StandardError.ReadToEndAsync();
						Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
						using (token.Register(delegate
						{
							Kill(process);
						}))
						{
							process.WaitForExit();
						}
						token.ThrowIfCancellationRequested();
						string stderr = stderrTask.GetAwaiter().GetResult().Trim();
						stdoutTask.GetAwaiter().GetResult();
						if (process.ExitCode != 0)
						{
							throw new InvalidOperationException("MinerU 识别失败：" + stderr);
						}
						string mdPath = Path.Combine(workDir, fileNameWithoutExtension, "auto", fileNameWithoutExtension + ".md");
						if (!File.Exists(mdPath))
						{
							throw new InvalidOperationException("MinerU 没有生成 Markdown：" + stderr);
						}
						string markdown = File.ReadAllText(mdPath, Encoding.UTF8).Trim();
						if (markdown.Length == 0)
						{
							throw new InvalidOperationException("没有识别到可读文字，请换一张更清晰的图片或 PDF。");
						}
						TryWriteCache(root, cacheKey, markdown);
						return markdown;
					}
					finally
					{
						if (process != null)
						{
							((IDisposable)process).Dispose();
						}
					}
				}
			}
			finally
			{
				TryDelete(workDir);
			}
		}

		private static string TryOcrViaResidentServer(string root, string imagePath, CancellationToken token)
		{
			try
			{
				int port;
				string authToken;
				if (!EnsureOcrServerRunning(root, token, out port, out authToken))
				{
					return null;
				}
				JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 67108864 };
				string bodyJson = ser.Serialize(new Dictionary<string, object> { { "path", imagePath } });
				using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + port + "/ocr"))
				{
					req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
					req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
					using (HttpResponseMessage resp = SharedOcrHttp.SendAsync(req, token).GetAwaiter().GetResult())
					{
						if (!resp.IsSuccessStatusCode)
						{
							return null;
						}
						string respJson = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
						Dictionary<string, object> dict = ser.DeserializeObject(respJson) as Dictionary<string, object>;
						object textObj;
						if (dict != null && dict.TryGetValue("text", out textObj) && textObj != null)
						{
							string txt = textObj.ToString().Trim();
							return txt.Length > 0 ? txt : null;
						}
					}
				}
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch
			{
			}
			return null;
		}

		private static string TryExtractPdfViaResidentServer(string root, string pdfPath, CancellationToken token)
		{
			try
			{
				int port;
				string authToken;
				if (!EnsureOcrServerRunning(root, token, out port, out authToken))
				{
					return null;
				}
				using (HttpClient client = new HttpClient(new HttpClientHandler { UseProxy = false }))
				{
					client.Timeout = TimeSpan.FromSeconds(120);
					client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
					JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 67108864 };
					string bodyJson = ser.Serialize(new Dictionary<string, object> { { "path", pdfPath } });
					using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + port + "/extract_pdf"))
					{
						req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
						using (token.Register(delegate { client.CancelPendingRequests(); }))
						{
							HttpResponseMessage resp = client.SendAsync(req, token).GetAwaiter().GetResult();
							if (!resp.IsSuccessStatusCode) return null;
							string respJson = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
							Dictionary<string, object> dict = ser.DeserializeObject(respJson) as Dictionary<string, object>;
							object textObj;
							if (dict != null && dict.TryGetValue("text", out textObj) && textObj != null)
							{
								string txt = textObj.ToString().Trim();
								return txt.Length > 0 ? txt : null;
							}
						}
					}
				}
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch
			{
			}
			return null;
		}

		/// <summary>
		/// 08 重复插图去重映射：按内容 SHA-256 摘要归并完全相同的插图文件，只把唯一图片送去 OCR，摘要失败则按独立项保留。
		/// </summary>
		internal static int[] BuildMediaMap(IList<string> paths, List<string> uniquePaths, CancellationToken token)
		{
			if (paths == null || paths.Count == 0)
			{
				return new int[0];
			}
			int[] map = new int[paths.Count];
			Dictionary<string, int> hashToUniqueIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			for (int i = 0; i < paths.Count; i++)
			{
				token.ThrowIfCancellationRequested();
				string p = paths[i];
				string hash = ComputeFileHash(p);
				int mapped;
				if (!string.IsNullOrEmpty(hash) && hashToUniqueIdx.TryGetValue(hash, out mapped))
				{
					map[i] = mapped;
				}
				else
				{
					int newIdx = uniquePaths.Count;
					uniquePaths.Add(p);
					if (!string.IsNullOrEmpty(hash))
					{
						hashToUniqueIdx[hash] = newIdx;
					}
					map[i] = newIdx;
				}
			}
			return map;
		}

		/// <summary>
		/// 08 按原插图位置无损回填去重后的 OCR 结果：回包数不匹配时返回 null 防止错位。
		/// </summary>
		internal static string ExpandMediaTexts(int[] originalToUnique, IList<string> uniqueTexts)
		{
			if (originalToUnique == null || originalToUnique.Length == 0 || uniqueTexts == null)
			{
				return null;
			}
			StringBuilder sb = new StringBuilder();
			for (int i = 0; i < originalToUnique.Length; i++)
			{
				int uIdx = originalToUnique[i];
				if (uIdx < 0 || uIdx >= uniqueTexts.Count)
				{
					return null;
				}
				string t = (uniqueTexts[uIdx] != null) ? uniqueTexts[uIdx].Trim() : "";
				if (!string.IsNullOrEmpty(t))
				{
					sb.AppendLine("### [文档插图 " + (i + 1) + " OCR 识别内容]");
					sb.AppendLine(t);
					sb.AppendLine();
				}
			}
			return sb.ToString().Trim();
		}

		private static string TryOcrPackageEmbeddedImages(string root, string pkgPath, string mediaPrefix, CancellationToken token)
		{
			if (!Available(root)) return null;
			string tmpDir = Path.Combine(Path.GetTempPath(), "AiDeskPkgImg_" + Guid.NewGuid().ToString("N").Substring(0, 8));
			try
			{
				List<string> imgPaths = new List<string>();
				using (Package package = Package.Open(pkgPath, FileMode.Open, FileAccess.Read, FileShare.Read))
				{
					int idx = 0;
					foreach (PackagePart part in package.GetParts())
					{
						token.ThrowIfCancellationRequested();
						string uri = part.Uri.ToString();
						if (!uri.StartsWith(mediaPrefix, StringComparison.OrdinalIgnoreCase)) continue;
						string ext = (Path.GetExtension(uri) ?? "").ToLowerInvariant();
						if (!IsImageExtension(ext)) continue;
						using (Stream s = part.GetStream(FileMode.Open, FileAccess.Read))
						{
							if (s.Length < 15360) continue; // 跳过 <15KB 小图标/装饰线
							Directory.CreateDirectory(tmpDir);
							string outImg = Path.Combine(tmpDir, "img_" + (++idx) + ext);
							using (FileStream fs = File.Create(outImg))
							{
								s.CopyTo(fs);
							}
							imgPaths.Add(outImg);
							if (imgPaths.Count >= 12) break;
						}
					}
				}
				if (imgPaths.Count == 0) return null;

				List<string> uniquePaths = new List<string>();
				int[] originalToUnique = BuildMediaMap(imgPaths, uniquePaths, token);
				if (uniquePaths.Count == 0) return null;

				int port;
				string authToken;
				if (!EnsureOcrServerRunning(root, token, out port, out authToken)) return null;
				using (HttpClient client = new HttpClient(new HttpClientHandler { UseProxy = false }))
				{
					client.Timeout = TimeSpan.FromSeconds(90);
					client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
					JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 67108864 };
					string bodyJson = ser.Serialize(new Dictionary<string, object> { { "paths", uniquePaths.ToArray() } });
					using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + port + "/ocr_batch"))
					{
						req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
						using (token.Register(delegate { client.CancelPendingRequests(); }))
						{
							HttpResponseMessage resp = client.SendAsync(req, token).GetAwaiter().GetResult();
							if (!resp.IsSuccessStatusCode) return null;
							string respJson = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
							Dictionary<string, object> dict = ser.DeserializeObject(respJson) as Dictionary<string, object>;
							object textsObj;
							if (dict != null && dict.TryGetValue("texts", out textsObj) && textsObj is object[])
							{
								object[] rawArr = (object[])textsObj;
								if (rawArr.Length != uniquePaths.Count)
								{
									return null;
								}
								List<string> uniqueTexts = new List<string>(rawArr.Length);
								for (int i = 0; i < rawArr.Length; i++)
								{
									uniqueTexts.Add(rawArr[i] != null ? rawArr[i].ToString() : "");
								}
								return ExpandMediaTexts(originalToUnique, uniqueTexts);
							}
						}
					}
				}
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch
			{
			}
			finally
			{
				TryDelete(tmpDir);
			}
			return null;
		}

		private static bool EnsureOcrServerRunning(string root, CancellationToken token, out int port, out string authToken)
		{
			token.ThrowIfCancellationRequested();
			Process server;
			lock (OcrServerLock)
			{
				if (ocrServerProcess != null && !ocrServerProcess.HasExited)
				{
					port = ocrServerPort;
					authToken = ocrServerToken;
					if (ocrServerReady) return true;
				}
				else if (!StartOcrServer(root, out port, out authToken))
				{
					return false;
				}
				server = ocrServerProcess;
			}

			// A prewarm and the first attachment may be waiting for the same process.
			using (HttpClient client = new HttpClient(new HttpClientHandler { UseProxy = false }))
			{
				client.Timeout = TimeSpan.FromSeconds(1.5);
				client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
				DateTime deadline = DateTime.UtcNow.AddSeconds(25);
				while (DateTime.UtcNow < deadline)
				{
					token.ThrowIfCancellationRequested();
					lock (OcrServerLock)
					{
						if (server != ocrServerProcess || server.HasExited) return false;
						if (ocrServerReady) return true;
					}
					try
					{
						using (HttpResponseMessage resp = client.GetAsync("http://127.0.0.1:" + port + "/health", token).GetAwaiter().GetResult())
						{
							if (resp.IsSuccessStatusCode)
							{
								lock (OcrServerLock)
								{
									if (server != ocrServerProcess || server.HasExited) return false;
									ocrServerReady = true;
									return true;
								}
							}
						}
					}
					catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
					catch (HttpRequestException) { }
					token.WaitHandle.WaitOne(80);
				}
			}
			return false;
		}

		private static bool StartOcrServer(string root, out int port, out string authToken)
		{
			ShutdownUnlocked();
			ocrServerReady = false;
			EnsureBootstrapUpToDate(root);
			string runtimeDir = Path.Combine(root, "runtime", "mineru");
			string pythonExe = Path.Combine(runtimeDir, "python", "python.exe");
			string bootstrap = Path.Combine(runtimeDir, "offline_bootstrap.py");
			if (!File.Exists(pythonExe) || !File.Exists(bootstrap))
			{
				port = 0;
				authToken = null;
				return false;
			}
			string workDir = Path.Combine(root, "data", "ocr-server");
			Directory.CreateDirectory(workDir);
			string modelsDir = Path.Combine(runtimeDir, "models");
			string mineruConfigPath = Path.Combine(workDir, "mineru.json");
			File.WriteAllText(mineruConfigPath, new JavaScriptSerializer().Serialize(new Dictionary<string, object> {
			{
				"models-dir",
				new Dictionary<string, object> { { "pipeline", modelsDir } }
			} }), new UTF8Encoding(false));
			string ftLangDir = ResolveLanguageModelDir(runtimeDir);
			port = FindFreePort(18280);
			authToken = GenerateToken();

			ProcessStartInfo startInfo = new ProcessStartInfo();
			startInfo.FileName = pythonExe;
			startInfo.Arguments = Quote(bootstrap) + " --ocr-server --port " + port + " --token " + authToken;
			ConfigurePythonEnv(startInfo, runtimeDir, workDir, ftLangDir, mineruConfigPath);
			startInfo.RedirectStandardOutput = false;
			startInfo.RedirectStandardError = false;

			ocrServerJob = new ProcessJob();
			ocrServerProcess = Process.Start(startInfo);
			if (ocrServerProcess == null)
			{
				port = 0;
				authToken = null;
				return false;
			}
			SystemGuard.ApplyProcessGuard(ocrServerProcess, ocrServerJob, SystemGuard.DetectCurrentProfile(false), true);
			ocrServerPort = port;
			ocrServerToken = authToken;
			return true;
		}

		private static void ShutdownUnlocked()
		{
			try
			{
				if (ocrServerProcess != null && !ocrServerProcess.HasExited)
				{
					ocrServerProcess.Kill();
					ocrServerProcess.WaitForExit(2000);
				}
			}
			catch
			{
			}
			if (ocrServerProcess != null)
			{
				ocrServerProcess.Dispose();
				ocrServerProcess = null;
			}
			if (ocrServerJob != null)
			{
				ocrServerJob.Dispose();
				ocrServerJob = null;
			}
		}

		private static void ConfigurePythonEnv(ProcessStartInfo startInfo, string runtimeDir, string workDir, string ftLangDir, string mineruConfigPath)
		{
			startInfo.WorkingDirectory = runtimeDir;
			startInfo.UseShellExecute = false;
			startInfo.CreateNoWindow = true;
			startInfo.RedirectStandardOutput = true;
			startInfo.RedirectStandardError = true;
			if (!string.IsNullOrEmpty(mineruConfigPath))
			{
				Set(startInfo, "MINERU_TOOLS_CONFIG_JSON", mineruConfigPath);
			}
			Set(startInfo, "MINERU_MODEL_SOURCE", "local");
			Set(startInfo, "MINERU_VIRTUAL_VRAM_SIZE", "1");
			Set(startInfo, "MINERU_DEVICE_MODE", "cpu");
			Set(startInfo, "HF_HUB_OFFLINE", "1");
			Set(startInfo, "TRANSFORMERS_OFFLINE", "1");
			Set(startInfo, "HF_HUB_DISABLE_TELEMETRY", "1");
			Set(startInfo, "DO_NOT_TRACK", "1");
			Set(startInfo, "NO_ALBUMENTATIONS_UPDATE", "1");
			Set(startInfo, "PYTHONUTF8", "1");
			Set(startInfo, "PYTHONDONTWRITEBYTECODE", "1");
			// 防止 PyTorch / OpenMP / OpenCV 掀起线程风暴占满 100% CPU，并按内存水位注入低配自动回收时长
			ComputeProfile ocrProfile = SystemGuard.DetectCurrentProfile(false);
			string ocrThreadsStr = Math.Max(1, ocrProfile.OcrThreads).ToString();
			Set(startInfo, "OMP_NUM_THREADS", ocrThreadsStr);
			Set(startInfo, "MKL_NUM_THREADS", ocrThreadsStr);
			Set(startInfo, "OPENBLAS_NUM_THREADS", ocrThreadsStr);
			Set(startInfo, "TORCH_NUM_THREADS", ocrThreadsStr);
			Set(startInfo, "AIDESK_OCR_THREADS", ocrThreadsStr);
			if (ocrProfile.OcrIdleReleaseSeconds > 0)
			{
				Set(startInfo, "AIDESK_OCR_IDLE_SEC", ocrProfile.OcrIdleReleaseSeconds.ToString());
			}
			Set(startInfo, "TEMP", workDir);
			Set(startInfo, "TMP", workDir);
			Set(startInfo, "HOME", workDir);
			Set(startInfo, "USERPROFILE", workDir);
			Set(startInfo, "XDG_CACHE_HOME", Path.Combine(workDir, "cache"));
			Set(startInfo, "FTLANG_CACHE", ftLangDir);
			Set(startInfo, "YOLO_CONFIG_DIR", Path.Combine(workDir, "ultralytics"));
			Set(startInfo, "PATH", Path.Combine(runtimeDir, "python") + ";" + Path.Combine(runtimeDir, "python", "Scripts") + ";" + Path.Combine(runtimeDir, "python", "Library", "bin") + ";C:\\Windows\\System32;C:\\Windows");
			Set(startInfo, "PYTHONPATH", runtimeDir + ";" + Path.Combine(runtimeDir, "python", "Lib", "site-packages"));
		}

		private static int FindFreePort(int preferred)
		{
			for (int p = preferred; p < preferred + 100; p++)
			{
				TcpListener listener = new TcpListener(IPAddress.Loopback, p);
				try
				{
					listener.Start();
					return p;
				}
				catch (SocketException)
				{
				}
				finally
				{
					listener.Stop();
				}
			}
			return preferred;
		}

		private static string GenerateToken()
		{
			byte[] bytes = new byte[16];
			using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
			{
				rng.GetBytes(bytes);
			}
			StringBuilder sb = new StringBuilder(32);
			for (int i = 0; i < bytes.Length; i++)
			{
				sb.Append(bytes[i].ToString("x2"));
			}
			return sb.ToString();
		}

		/// <summary>
		/// 纯 C# 零外部依赖解析 .docx。若检测到嵌入图片、数学公式或嵌入式对象，返回 null 自动回退到 LibreOffice + MinerU。
		/// </summary>
		internal static string TryExtractDocxFast(string docxPath)
		{
			try
			{
				using (Package package = Package.Open(docxPath, FileMode.Open, FileAccess.Read, FileShare.Read))
				{
					foreach (PackagePart part in package.GetParts())
					{
						string uri = part.Uri.ToString();
						if (uri.StartsWith("/word/media/", StringComparison.OrdinalIgnoreCase) ||
							uri.StartsWith("/word/embeddings/", StringComparison.OrdinalIgnoreCase))
						{
							return null;
						}
					}
					Uri docUri = new Uri("/word/document.xml", UriKind.Relative);
					if (!package.PartExists(docUri))
					{
						return null;
					}
					PackagePart docPart = package.GetPart(docUri);
					XmlDocument xml = new XmlDocument();
					xml.XmlResolver = null;
					using (Stream stream = docPart.GetStream(FileMode.Open, FileAccess.Read))
					{
						xml.Load(stream);
					}
					if (xml.GetElementsByTagName("oMath", "http://schemas.openxmlformats.org/officeDocument/2006/math").Count > 0 ||
						xml.GetElementsByTagName("oMathPara", "http://schemas.openxmlformats.org/officeDocument/2006/math").Count > 0 ||
						xml.GetElementsByTagName("drawing", "http://schemas.openxmlformats.org/wordprocessingml/2006/main").Count > 0 ||
						xml.GetElementsByTagName("pict", "http://schemas.openxmlformats.org/wordprocessingml/2006/main").Count > 0)
					{
						return null;
					}
					XmlNamespaceManager ns = new XmlNamespaceManager(xml.NameTable);
					ns.AddNamespace("w", "http://schemas.openxmlformats.org/wordprocessingml/2006/main");
					XmlNode body = xml.SelectSingleNode("/w:document/w:body", ns);
					if (body == null)
					{
						return null;
					}
					StringBuilder sb = new StringBuilder();
					foreach (XmlNode child in body.ChildNodes)
					{
						if (child.LocalName == "p")
						{
							string line = ExtractParagraphText(child, ns);
							if (!string.IsNullOrWhiteSpace(line))
							{
								sb.AppendLine(line);
							}
						}
						else if (child.LocalName == "tbl")
						{
							string tableMd = ExtractTableMarkdown(child, ns);
							if (!string.IsNullOrWhiteSpace(tableMd))
							{
								sb.AppendLine();
								sb.AppendLine(tableMd);
							}
						}
					}
					string result = sb.ToString().Trim();
					return result.Length > 0 ? result : null;
				}
			}
			catch
			{
				return null;
			}
		}

		private static string ExtractParagraphText(XmlNode paragraph, XmlNamespaceManager ns)
		{
			StringBuilder sb = new StringBuilder();
			XmlNode styleNode = paragraph.SelectSingleNode("w:pPr/w:pStyle", ns);
			string prefix = "";
			if (styleNode != null && styleNode.Attributes != null)
			{
				XmlAttribute valAttr = styleNode.Attributes["w:val"] ?? styleNode.Attributes["val"];
				if (valAttr != null)
				{
					string style = valAttr.Value ?? "";
					if (style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) && style.Length > 7)
					{
						int level;
						if (int.TryParse(style.Substring(7), out level) && level >= 1 && level <= 6)
						{
							prefix = new string('#', level) + " ";
						}
					}
				}
			}
			XmlNodeList nodes = paragraph.SelectNodes(".//w:t | .//w:tab | .//w:br", ns);
			if (nodes != null)
			{
				foreach (XmlNode node in nodes)
				{
					if (node.LocalName == "t")
					{
						sb.Append(node.InnerText);
					}
					else if (node.LocalName == "tab")
					{
						sb.Append('\t');
					}
					else if (node.LocalName == "br")
					{
						sb.Append('\n');
					}
				}
			}
			string text = sb.ToString().Trim();
			return text.Length > 0 ? (prefix + text) : "";
		}

		private static string ExtractTableMarkdown(XmlNode table, XmlNamespaceManager ns)
		{
			XmlNodeList rows = table.SelectNodes("w:tr", ns);
			if (rows == null || rows.Count == 0)
			{
				return "";
			}
			StringBuilder sb = new StringBuilder();
			bool headerDone = false;
			foreach (XmlNode row in rows)
			{
				XmlNodeList cells = row.SelectNodes("w:tc", ns);
				if (cells == null || cells.Count == 0)
				{
					continue;
				}
				sb.Append('|');
				for (int i = 0; i < cells.Count; i++)
				{
					StringBuilder cellText = new StringBuilder();
					XmlNodeList ps = cells[i].SelectNodes("w:p", ns);
					if (ps != null)
					{
						foreach (XmlNode p in ps)
						{
							string t = ExtractParagraphText(p, ns);
							if (t.Length > 0)
							{
								if (cellText.Length > 0)
								{
									cellText.Append(' ');
								}
								cellText.Append(t.Replace("|", "\\|").Replace("\r", "").Replace("\n", " "));
							}
						}
					}
					sb.Append(' ').Append(cellText.ToString()).Append(" |");
				}
				sb.AppendLine();
				if (!headerDone)
				{
					sb.Append('|');
					for (int i = 0; i < cells.Count; i++)
					{
						sb.Append(" --- |");
					}
					sb.AppendLine();
					headerDone = true;
				}
			}
			return sb.ToString().Trim();
		}

		private static string ComputeFileHash(string path)
		{
			try
			{
				using (SHA256 sha = SHA256.Create())
				using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
				{
					byte[] hash = sha.ComputeHash(fs);
					StringBuilder sb = new StringBuilder(hash.Length * 2);
					for (int i = 0; i < hash.Length; i++)
					{
						sb.Append(hash[i].ToString("x2"));
					}
					return sb.ToString();
				}
			}
			catch
			{
				return null;
			}
		}

		private static string TryReadCache(string root, string hash)
		{
			if (string.IsNullOrEmpty(hash))
			{
				return null;
			}
			try
			{
				string cacheFile = Path.Combine(root, "data", "ocr-cache", CacheVersion + "-" + hash + ".md");
				if (File.Exists(cacheFile))
				{
					string content = File.ReadAllText(cacheFile, Encoding.UTF8).Trim();
					if (content.Length > 0)
					{
						return content;
					}
				}
			}
			catch
			{
			}
			return null;
		}

		private static void TryWriteCache(string root, string hash, string markdown)
		{
			if (string.IsNullOrEmpty(hash) || string.IsNullOrWhiteSpace(markdown))
			{
				return;
			}
			try
			{
				string cacheDir = Path.Combine(root, "data", "ocr-cache");
				Directory.CreateDirectory(cacheDir);
				string cacheFile = Path.Combine(cacheDir, CacheVersion + "-" + hash + ".md");
				File.WriteAllText(cacheFile, markdown, new UTF8Encoding(false));
			}
			catch
			{
			}
		}

		private static string ResolveLanguageModelDir(string runtime)
		{
			string srcFile = Path.Combine(runtime, "python", "Lib", "site-packages", "fast_langdetect", "ft_detect", "resources", "lid.176.ftz");
			if (!File.Exists(srcFile))
			{
				throw new InvalidOperationException("MinerU 语言识别模型不完整，请保留整个 runtime 目录。");
			}
			string cacheDir = Path.Combine(Path.GetTempPath(), "aidesk-ft-cache");
			Directory.CreateDirectory(cacheDir);
			string dstFile = Path.Combine(cacheDir, "lid.176.ftz");
			if (!File.Exists(dstFile) || new FileInfo(dstFile).Length != new FileInfo(srcFile).Length)
			{
				File.Copy(srcFile, dstFile, true);
			}
			return cacheDir;
		}

		private static void Set(ProcessStartInfo start, string name, string value)
		{
			start.EnvironmentVariables[name] = value;
		}

		private static bool IsImageExtension(string ext)
		{
			switch (ext)
			{
			case ".png":
			case ".jpg":
			case ".jpeg":
			case ".bmp":
			case ".gif":
			case ".webp":
				return true;
			default:
				return false;
			}
		}

		internal static string PrepareOptimizedImageForOcr(string imagePath, string workDir, int maxSide)
		{
			if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath) || maxSide < 400)
			{
				return imagePath;
			}
			try
			{
				using (System.Drawing.Image src = System.Drawing.Image.FromFile(imagePath))
				{
					if (src.Width <= maxSide && src.Height <= maxSide)
					{
						return imagePath;
					}
					double scale = Math.Min((double)maxSide / src.Width, (double)maxSide / src.Height);
					int nw = Math.Max(1, (int)Math.Round(src.Width * scale));
					int nh = Math.Max(1, (int)Math.Round(src.Height * scale));
					Directory.CreateDirectory(workDir);
					string outPath = Path.Combine(workDir, "ocr_opt_" + Path.GetFileNameWithoutExtension(imagePath) + ".png");
					using (System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(nw, nh))
					using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(bmp))
					{
						g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
						g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
						g.DrawImage(src, 0, 0, nw, nh);
						bmp.Save(outPath, System.Drawing.Imaging.ImageFormat.Png);
					}
					return outPath;
				}
			}
			catch
			{
				return imagePath;
			}
		}

		private static bool IsImageOrPdf(string extension)
		{
			string ext = (extension ?? "").ToLowerInvariant();
			return IsImageExtension(ext) || ext == ".pdf";
		}

		private static string ConvertWord(string root, string path, string output, CancellationToken token)
		{
			string text = Path.Combine(root, "runtime", "libreoffice", "program");
			string text2 = Path.Combine(text, "soffice.com");
			if (!File.Exists(text2))
			{
				text2 = Path.Combine(text, "soffice.exe");
			}
			if (!File.Exists(text2))
			{
				throw new InvalidOperationException("缺少内置 Word 转换程序。");
			}
			string text3 = Path.Combine(output, "office-profile").Replace("\\", "/");
			ProcessStartInfo processStartInfo = new ProcessStartInfo();
			processStartInfo.FileName = text2;
			processStartInfo.Arguments = "-env:UserInstallation=file:///" + text3 + " --headless --convert-to pdf --outdir " + Quote(output) + " " + Quote(path);
			processStartInfo.WorkingDirectory = text;
			processStartInfo.UseShellExecute = false;
			processStartInfo.CreateNoWindow = true;
			processStartInfo.RedirectStandardOutput = true;
			processStartInfo.RedirectStandardError = true;
			Set(processStartInfo, "TEMP", output);
			Set(processStartInfo, "TMP", output);
			Set(processStartInfo, "HOME", output);
			Set(processStartInfo, "USERPROFILE", output);
			Set(processStartInfo, "SAL_DISABLE_OPENCL", "1");
			Set(processStartInfo, "SAL_USE_VCLPLUGIN", "svp");
			using (ProcessJob job = new ProcessJob())
			{
				Process process = Process.Start(processStartInfo);
				try
				{
					if (process == null)
					{
						throw new InvalidOperationException("Word 转换程序启动失败。");
					}
					job.Assign(process);
					Task<string> task = process.StandardError.ReadToEndAsync();
					Task<string> task2 = process.StandardOutput.ReadToEndAsync();
					using (token.Register(delegate
					{
						Kill(process);
					}))
					{
						process.WaitForExit();
					}
					token.ThrowIfCancellationRequested();
					string text4 = (task2.GetAwaiter().GetResult() + "\r\n" + task.GetAwaiter().GetResult()).Trim();
					string text5 = Path.Combine(output, Path.GetFileNameWithoutExtension(path) + ".pdf");
					if (process.ExitCode != 0 || !File.Exists(text5))
					{
						throw new InvalidOperationException("Word 转 PDF 失败：" + text4);
					}
					return text5;
				}
				finally
				{
					if (process != null)
					{
						((IDisposable)process).Dispose();
					}
				}
			}
		}

		private static string Quote(string value)
		{
			string input = Regex.Replace(value, "(\\\\*)\"", "$1$1\\\"");
			return "\"" + Regex.Replace(input, "(\\\\+)$", "$1$1") + "\"";
		}

		private static void Kill(Process process)
		{
			try
			{
				if (!process.HasExited)
				{
					process.Kill();
				}
			}
			catch
			{
			}
		}

		private static void TryDelete(string path)
		{
			try
			{
				if (Directory.Exists(path))
				{
					Directory.Delete(path, true);
				}
			}
			catch (IOException)
			{
			}
			catch (UnauthorizedAccessException)
			{
			}
		}
	}
}
