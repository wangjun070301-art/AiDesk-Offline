using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;

namespace AiDesk
{
	internal sealed class UpdateCheckResult
	{
		public bool HasUpdate;
		public string CurrentVersion;
		public string LatestVersion;
		public string DownloadUrl;
		public string ReleaseNotes;
		public string Error;
	}

	internal static class Updater
	{
		public const string CurrentVersion = "4.2.0";
		public const string Repo = "wangjun070301-art/AiDesk-Offline";

		private static readonly string[] DraftModelUrls = new string[]
		{
			"https://www.modelscope.cn/models/unsloth/Qwen3-0.6B-GGUF/resolve/master/Qwen3-0.6B-Q4_K_M.gguf",
			"https://hf-mirror.com/unsloth/Qwen3-0.6B-GGUF/resolve/main/Qwen3-0.6B-Q4_K_M.gguf"
		};

		private static readonly string[] VersionCheckUrls = new string[]
		{
			"https://ghfast.top/https://raw.githubusercontent.com/wangjun070301-art/AiDesk-Offline/main/release/latest-version.json",
			"https://raw.githubusercontent.com/wangjun070301-art/AiDesk-Offline/main/release/latest-version.json",
			"https://gh-proxy.com/https://raw.githubusercontent.com/wangjun070301-art/AiDesk-Offline/main/release/latest-version.json",
			"https://api.github.com/repos/wangjun070301-art/AiDesk-Offline/releases/latest"
		};

		private static readonly string[] MirrorPrefixes = new string[]
		{
			"https://ghfast.top/",
			"https://gh-proxy.com/",
			""
		};

		internal static int CompareVersions(string a, string b)
		{
			Version va = ParseVersionSafe(a);
			Version vb = ParseVersionSafe(b);
			return va.CompareTo(vb);
		}

		private static Version ParseVersionSafe(string v)
		{
			if (string.IsNullOrWhiteSpace(v))
			{
				return new Version(0, 0, 0);
			}
			string cleaned = v.Trim().TrimStart('v', 'V');
			int dash = cleaned.IndexOf('-');
			if (dash > 0)
			{
				cleaned = cleaned.Substring(0, dash);
			}
			Version parsed;
			if (Version.TryParse(cleaned, out parsed))
			{
				return parsed;
			}
			return new Version(0, 0, 0);
		}

		public static UpdateCheckResult CheckForUpdate()
		{
			UpdateCheckResult res = new UpdateCheckResult
			{
				CurrentVersion = CurrentVersion,
				LatestVersion = CurrentVersion
			};
			try
			{
				ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls;
			}
			catch
			{
			}

			string cacheBust = DateTime.UtcNow.Ticks.ToString();
			JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 8388608 };
			bool anyValidResponse = false;
			UpdateCheckResult bestRes = null;

			foreach (string rawUrl in VersionCheckUrls)
			{
				string checkUrl = rawUrl.IndexOf("api.github.com", StringComparison.OrdinalIgnoreCase) >= 0
					? rawUrl
					: (rawUrl + "?t=" + cacheBust);
				string json = FetchTextWithCurlFallback(checkUrl, 7000);
				if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith("{"))
				{
					continue;
				}
				try
				{
					Dictionary<string, object> obj = ser.DeserializeObject(json) as Dictionary<string, object>;
					if (obj == null) continue;

					UpdateCheckResult candidate = new UpdateCheckResult
					{
						CurrentVersion = CurrentVersion,
						LatestVersion = CurrentVersion
					};
					if (obj.ContainsKey("version"))
					{
						candidate.LatestVersion = Convert.ToString(obj["version"] ?? "").Trim().TrimStart('v', 'V');
						candidate.DownloadUrl = obj.ContainsKey("download_url") ? Convert.ToString(obj["download_url"] ?? "") : "";
						candidate.ReleaseNotes = obj.ContainsKey("notes") ? Convert.ToString(obj["notes"] ?? "") : "";
						candidate.HasUpdate = CompareVersions(candidate.LatestVersion, CurrentVersion) > 0 && !string.IsNullOrEmpty(candidate.DownloadUrl);
					}
					else if (obj.ContainsKey("tag_name"))
					{
						string tag = Convert.ToString(obj["tag_name"] ?? "").Trim();
						candidate.LatestVersion = tag.TrimStart('v', 'V');
						candidate.ReleaseNotes = obj.ContainsKey("body") ? Convert.ToString(obj["body"] ?? "") : "";
						object[] assets = obj.ContainsKey("assets") ? (obj["assets"] as object[]) : null;
						if (assets != null)
						{
							foreach (object item in assets)
							{
								Dictionary<string, object> asset = item as Dictionary<string, object>;
								if (asset == null) continue;
								string name = asset.ContainsKey("name") ? Convert.ToString(asset["name"] ?? "") : "";
								if (string.Equals(name, "AiDesk.exe", StringComparison.OrdinalIgnoreCase))
								{
									candidate.DownloadUrl = asset.ContainsKey("browser_download_url") ? Convert.ToString(asset["browser_download_url"] ?? "") : "";
									break;
								}
							}
						}
						candidate.HasUpdate = CompareVersions(candidate.LatestVersion, CurrentVersion) > 0 && !string.IsNullOrEmpty(candidate.DownloadUrl);
					}
					else
					{
						continue;
					}

					anyValidResponse = true;
					if (bestRes == null || CompareVersions(candidate.LatestVersion, bestRes.LatestVersion) > 0)
					{
						bestRes = candidate;
					}
					// 一旦发现确有新版立即返回；若当前节点返回旧缓存版本，继续核查下一个节点避免被 CDN 旧缓存误导
					if (bestRes.HasUpdate)
					{
						return bestRes;
					}
				}
				catch
				{
				}
			}

			// 兜底：若 JSON 节点受 GitHub CDN 5 分钟缓存影响未检出新版，直接读取 releases/latest 零缓存 302 跳转头
			if (bestRes == null || !bestRes.HasUpdate)
			{
				UpdateCheckResult liveTag = TryCheckLatestReleaseRedirect();
				if (liveTag != null)
				{
					anyValidResponse = true;
					if (bestRes == null || CompareVersions(liveTag.LatestVersion, bestRes.LatestVersion) > 0)
					{
						bestRes = liveTag;
					}
				}
			}

			if (!anyValidResponse || bestRes == null)
			{
				res.Error = "无法连接到更新服务器（离线模式下无需更新）。";
				return res;
			}
			return bestRes;
		}

		private static UpdateCheckResult TryCheckLatestReleaseRedirect()
		{
			try
			{
				HttpWebRequest req = (HttpWebRequest)WebRequest.Create("https://github.com/" + Repo + "/releases/latest");
				req.Method = "HEAD";
				req.AllowAutoRedirect = false;
				req.Timeout = 4500;
				req.UserAgent = "AiDesk/" + CurrentVersion;
				using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
				{
					string loc = resp.Headers["Location"];
					return ParseReleaseRedirectLocation(loc);
				}
			}
			catch (WebException wex)
			{
				try
				{
					HttpWebResponse resp = wex.Response as HttpWebResponse;
					if (resp != null)
					{
						string loc = resp.Headers["Location"];
						return ParseReleaseRedirectLocation(loc);
					}
				}
				catch
				{
				}
			}
			catch
			{
			}
			return null;
		}

		internal static UpdateCheckResult ParseReleaseRedirectLocation(string location)
		{
			if (string.IsNullOrWhiteSpace(location)) return null;
			int idx = location.IndexOf("/releases/tag/", StringComparison.OrdinalIgnoreCase);
			if (idx < 0) return null;
			string tag = location.Substring(idx + "/releases/tag/".Length).Trim().TrimEnd('/');
			int q = tag.IndexOf('?');
			if (q >= 0) tag = tag.Substring(0, q);
			string ver = tag.TrimStart('v', 'V');
			if (string.IsNullOrEmpty(ver)) return null;
			string downloadUrl = "https://github.com/" + Repo + "/releases/download/" + tag + "/AiDesk.exe";
			return new UpdateCheckResult
			{
				CurrentVersion = CurrentVersion,
				LatestVersion = ver,
				DownloadUrl = downloadUrl,
				ReleaseNotes = "检测到最新 GitHub Release " + tag + "，点击即可一键热更新。",
				HasUpdate = CompareVersions(ver, CurrentVersion) > 0
			};
		}

		public static bool DownloadAndApplyHotUpdate(string downloadUrl, string currentExePath, out string error)
		{
			error = null;
			if (string.IsNullOrWhiteSpace(downloadUrl) || !File.Exists(currentExePath))
			{
				error = "更新地址或当前程序路径无效。";
				return false;
			}
			string tempExe = Path.Combine(Path.GetTempPath(), "AiDesk-update-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
			bool downloaded = false;
			foreach (string prefix in MirrorPrefixes)
			{
				string url = string.IsNullOrEmpty(prefix) ? downloadUrl : (prefix + downloadUrl);
				try
				{
					using (WebClient wc = new WebClient())
					{
						wc.Headers.Add("User-Agent", "AiDesk-Updater/" + CurrentVersion);
						wc.DownloadFile(url, tempExe);
					}
					byte[] head = new byte[2];
					using (FileStream fs = File.OpenRead(tempExe))
					{
						if (fs.Length > 50000 && fs.Read(head, 0, 2) == 2 && head[0] == 0x4D && head[1] == 0x5A)
						{
							downloaded = true;
							break;
						}
					}
					try { File.Delete(tempExe); } catch { }
				}
				catch
				{
					try { if (File.Exists(tempExe)) File.Delete(tempExe); } catch { }
				}
			}

			if (!downloaded)
			{
				error = "下载更新文件失败，请稍后重试。";
				return false;
			}

			string scriptPath = Path.Combine(Path.GetTempPath(), "aidesk-hotupdate-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".cmd");
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("@echo off");
			sb.AppendLine("ping 127.0.0.1 -n 2 >nul");
			sb.AppendLine("copy /y \"" + tempExe + "\" \"" + currentExePath + "\" >nul");
			sb.AppendLine("if errorlevel 1 (");
			sb.AppendLine("  ping 127.0.0.1 -n 3 >nul");
			sb.AppendLine("  copy /y \"" + tempExe + "\" \"" + currentExePath + "\" >nul");
			sb.AppendLine(")");
			sb.AppendLine("del /f /q \"" + tempExe + "\" >nul 2>&1");
			sb.AppendLine("start \"\" \"" + currentExePath + "\"");
			sb.AppendLine("del /f /q \"%~f0\" >nul 2>&1");
			File.WriteAllText(scriptPath, sb.ToString(), Encoding.Default);

			ProcessStartInfo psi = new ProcessStartInfo
			{
				FileName = "cmd.exe",
				Arguments = "/c \"" + scriptPath + "\"",
				CreateNoWindow = true,
				UseShellExecute = false
			};
			Process.Start(psi);
			return true;
		}

		private static string FetchTextWithCurlFallback(string url, int timeoutMs)
		{
			try
			{
				using (Process p = new Process())
				{
					p.StartInfo = new ProcessStartInfo
					{
						FileName = "curl.exe",
						Arguments = "-fsSL --connect-timeout 5 --max-time 10 \"" + url + "\"",
						UseShellExecute = false,
						CreateNoWindow = true,
						RedirectStandardOutput = true,
						StandardOutputEncoding = Encoding.UTF8
					};
					p.Start();
					string output = p.StandardOutput.ReadToEnd();
					if (p.WaitForExit(timeoutMs) && p.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
					{
						return output;
					}
				}
			}
			catch
			{
			}
			return HttpGetText(url, timeoutMs);
		}

		private static string HttpGetText(string url, int timeoutMs)
		{
			try
			{
				HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
				req.UserAgent = "AiDesk-Updater/" + CurrentVersion;
				req.Timeout = timeoutMs;
				req.ReadWriteTimeout = timeoutMs;
				using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
				using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
				{
					return sr.ReadToEnd();
				}
			}
			catch
			{
				return null;
			}
		}

		/// <summary>
		/// 一键从魔搭国内 CDN 通过 8 线程 HTTP Range 极速并发下载 378 MB 的 Qwen3-0.6B Q4_K_M 草稿模型，带实时 MB/s 与百分比回调。
		/// </summary>
		public static bool DownloadDraftSpeculativeModel(string appRoot, Action<string, int> onProgress, System.Threading.CancellationToken token, out string error)
		{
			error = null;
			string modelsDir = Path.Combine(appRoot, "models");
			Directory.CreateDirectory(modelsDir);
			string finalPath = Path.Combine(modelsDir, "draft.gguf");
			string partPath = Path.Combine(modelsDir, "draft_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".downloading");

			try
			{
				ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls;
				ServicePointManager.DefaultConnectionLimit = 32;
			}
			catch
			{
			}

			foreach (string initialUrl in DraftModelUrls)
			{
				try
				{
					if (File.Exists(partPath)) File.Delete(partPath);
					if (onProgress != null) onProgress("正在连接魔搭国内高速节点并解析真实下载地址...", 0);

					string resolvedUrl;
					long totalLength;
					bool supportsRange;
					ResolveRedirectAndProbe(initialUrl, token, out resolvedUrl, out totalLength, out supportsRange);

					if (supportsRange && totalLength > 20 * 1048576L)
					{
						DownloadMultiThreadRange(resolvedUrl, partPath, totalLength, 8, onProgress, token);
					}
					else
					{
						DownloadSingleStream(resolvedUrl, partPath, totalLength, onProgress, token);
					}

					bool validGguf = false;
					byte[] magic = new byte[4];
					using (FileStream check = File.OpenRead(partPath))
					{
						if (check.Length > 200 * 1048576L && check.Read(magic, 0, 4) == 4 &&
							magic[0] == (byte)'G' && magic[1] == (byte)'G' && magic[2] == (byte)'U' && magic[3] == (byte)'F')
						{
							validGguf = true;
						}
					}
					// FileStream 关闭后再移动，并带重试防 Windows Defender 短暂扫描占用
					if (validGguf)
					{
						for (int mvTry = 0; mvTry < 6; mvTry++)
						{
							try
							{
								if (File.Exists(finalPath)) File.Delete(finalPath);
								File.Move(partPath, finalPath);
								if (onProgress != null) onProgress("下载与 GGUF 完整性校验完成 (100%)", 100);
								return true;
							}
							catch (IOException)
							{
								if (mvTry == 5) throw;
								System.Threading.Thread.Sleep(300);
							}
						}
					}
					try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
				}
				catch (OperationCanceledException)
				{
					try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
					error = "已取消下载。";
					return false;
				}
				catch (Exception ex)
				{
					try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
					error = ex.Message;
				}
			}

			if (string.IsNullOrEmpty(error))
			{
				error = "无法从魔搭或镜像站下载 0.6B 加速包，请检查网络。";
			}
			return false;
		}

		private static void ResolveRedirectAndProbe(string initialUrl, System.Threading.CancellationToken token, out string finalUrl, out long contentLength, out bool supportsRange)
		{
			string curUrl = initialUrl;
			contentLength = -1;
			supportsRange = false;
			for (int hop = 0; hop < 8; hop++)
			{
				token.ThrowIfCancellationRequested();
				HttpWebRequest req = (HttpWebRequest)WebRequest.Create(curUrl);
				req.Method = "GET";
				req.AddRange(0, 0);
				req.UserAgent = "AiDesk-Updater/" + CurrentVersion;
				req.Timeout = 15000;
				req.ReadWriteTimeout = 15000;
				req.AllowAutoRedirect = false;

				HttpWebResponse resp = null;
				using (token.Register(delegate { try { req.Abort(); } catch { } }))
				{
					try { resp = (HttpWebResponse)req.GetResponse(); }
					catch (WebException wex)
					{
						resp = wex.Response as HttpWebResponse;
						if (resp == null) throw;
					}
				}
				int code = (int)resp.StatusCode;
				if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
				{
					string loc = resp.Headers["Location"];
					resp.Close();
					if (string.IsNullOrWhiteSpace(loc)) throw new InvalidOperationException("重定向缺少 Location 头");
					curUrl = new Uri(new Uri(curUrl), loc).AbsoluteUri;
					continue;
				}
				if (code == 206)
				{
					string cr = resp.Headers["Content-Range"];
					if (!string.IsNullOrEmpty(cr))
					{
						int slash = cr.LastIndexOf('/');
						long parsed;
						if (slash > 0 && long.TryParse(cr.Substring(slash + 1).Trim(), out parsed) && parsed > 0)
						{
							contentLength = parsed;
							supportsRange = true;
						}
					}
					resp.Close();
					finalUrl = curUrl;
					return;
				}
				if (code >= 200 && code < 300)
				{
					contentLength = resp.ContentLength;
					supportsRange = false;
					resp.Close();
					finalUrl = curUrl;
					return;
				}
				resp.Close();
				throw new InvalidOperationException("HTTP " + code);
			}
			throw new InvalidOperationException("重定向次数过多。");
		}

		private static void DownloadMultiThreadRange(string url, string partPath, long totalBytes, int threadCount, Action<string, int> onProgress, System.Threading.CancellationToken token)
		{
			// 预分配目标文件，8 线程各自独立写入互不重叠的字节区间
			using (FileStream pre = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
			{
				pre.SetLength(totalBytes);
			}
			long chunkSize = (totalBytes + threadCount - 1) / threadCount;
			long totalDownloaded = 0;
			Stopwatch sw = Stopwatch.StartNew();
			object reportLock = new object();
			long lastReportMs = 0;
			Exception firstError = null;

			System.Threading.Tasks.Task[] tasks = new System.Threading.Tasks.Task[threadCount];
			for (int t = 0; t < threadCount; t++)
			{
				long start = t * chunkSize;
				if (start >= totalBytes)
				{
					tasks[t] = System.Threading.Tasks.Task.FromResult(0);
					continue;
				}
				long end = Math.Min(totalBytes - 1, start + chunkSize - 1);
				tasks[t] = System.Threading.Tasks.Task.Run(delegate
				{
					int retries = 3;
					long cursor = start;
					while (cursor <= end)
					{
						token.ThrowIfCancellationRequested();
						try
						{
							HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
							req.UserAgent = "AiDesk-Updater/" + CurrentVersion;
							req.Timeout = 20000;
							req.ReadWriteTimeout = 30000;
							req.AllowAutoRedirect = true;
							req.AddRange(cursor, end);

							using (token.Register(delegate { try { req.Abort(); } catch { } }))
							using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
							using (Stream input = resp.GetResponseStream())
							using (FileStream fs = new FileStream(partPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 65536))
							{
								fs.Seek(cursor, SeekOrigin.Begin);
								byte[] buf = new byte[65536];
								int n;
								while ((n = input.Read(buf, 0, buf.Length)) > 0)
								{
									token.ThrowIfCancellationRequested();
									fs.Write(buf, 0, n);
									cursor += n;
									long curTotal = System.Threading.Interlocked.Add(ref totalDownloaded, n);
									long nowMs = sw.ElapsedMilliseconds;
									if (onProgress != null && nowMs - System.Threading.Interlocked.Read(ref lastReportMs) >= 300)
									{
										lock (reportLock)
										{
											if (nowMs - lastReportMs >= 300)
											{
												lastReportMs = nowMs;
												double mb = curTotal / 1048576.0;
												double totalMb = totalBytes / 1048576.0;
												int pct = Math.Max(0, Math.Min(99, (int)(curTotal * 100L / totalBytes)));
												double sec = Math.Max(0.2, nowMs / 1000.0);
												double speed = mb / sec;
												double eta = (speed > 0.05) ? Math.Max(0.0, (totalMb - mb) / speed) : 0.0;
												onProgress(string.Format("8线程极速下载中：{0:F1} / {1:F1} MB ({2}%) · {3:F1} MB/s · 约剩 {4:F0} 秒", mb, totalMb, pct, speed, eta), pct);
											}
										}
									}
								}
							}
						}
						catch (OperationCanceledException)
						{
							throw;
						}
						catch (Exception ex)
						{
							retries--;
							if (retries <= 0)
							{
								System.Threading.Interlocked.CompareExchange(ref firstError, ex, null);
								throw;
							}
							System.Threading.Thread.Sleep(600);
						}
					}
				}, token);
			}

			try
			{
				System.Threading.Tasks.Task.WaitAll(tasks);
			}
			catch (AggregateException ae)
			{
				if (token.IsCancellationRequested) throw new OperationCanceledException(token);
				throw firstError ?? ae.Flatten().InnerException ?? ae;
			}
		}

		private static void DownloadSingleStream(string url, string partPath, long totalBytes, Action<string, int> onProgress, System.Threading.CancellationToken token)
		{
			HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
			req.UserAgent = "AiDesk-Updater/" + CurrentVersion;
			req.Timeout = 20000;
			req.ReadWriteTimeout = 30000;
			req.AllowAutoRedirect = true;
			Stopwatch sw = Stopwatch.StartNew();

			using (token.Register(delegate { try { req.Abort(); } catch { } }))
			using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
			using (Stream input = resp.GetResponseStream())
			using (FileStream output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
			{
				long total = (totalBytes > 0) ? totalBytes : resp.ContentLength;
				long written = 0;
				byte[] buf = new byte[65536];
				long lastMs = 0;
				int n;
				while ((n = input.Read(buf, 0, buf.Length)) > 0)
				{
					token.ThrowIfCancellationRequested();
					output.Write(buf, 0, n);
					written += n;
					long nowMs = sw.ElapsedMilliseconds;
					if (onProgress != null && nowMs - lastMs >= 300)
					{
						lastMs = nowMs;
						double mb = written / 1048576.0;
						double speed = mb / Math.Max(0.2, nowMs / 1000.0);
						if (total > 0)
						{
							int pct = Math.Max(0, Math.Min(99, (int)(written * 100L / total)));
							onProgress(string.Format("正在下载加速包：{0:F1} / {1:F1} MB ({2}%) · {3:F1} MB/s", mb, total / 1048576.0, pct, speed), pct);
						}
						else
						{
							onProgress(string.Format("正在下载加速包：{0:F1} MB · {1:F1} MB/s", mb, speed), 50);
						}
					}
				}
			}
		}

		public static bool RemoveDraftSpeculativeModel(string appRoot)
		{
			try
			{
				string finalPath = Path.Combine(appRoot, "models", "draft.gguf");
				if (File.Exists(finalPath))
				{
					File.Delete(finalPath);
					return true;
				}
			}
			catch
			{
			}
			return false;
		}
	}
}
