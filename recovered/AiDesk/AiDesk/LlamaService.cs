using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AiDesk
{
	internal sealed class LlamaService : IDisposable
	{
		private readonly string root;

		private readonly AppConfig config;

		private readonly int port;

		private readonly string apiKey;

		private readonly ProcessJob processJob;

		private readonly SemaphoreSlim lifecycleLock = new SemaphoreSlim(1, 1);

		private Process process;

		private bool healthy;

		private volatile bool isLoading;

		private string activeMode;

		private string activeBackend;

		private string activeModelName;

		private int activeContextSize;

		private bool disposed;

		private volatile bool draftDisabledForSession;

		private volatile bool forceCpuOnly;

		private ComputeProfile activeProfile;

		private ProcessGuardReport lastGuardReport;

		public bool ForceCpuOnly
		{
			get { return forceCpuOnly; }
			set { forceCpuOnly = value; }
		}

		public ProcessGuardReport LastGuardReport
		{
			get { return lastGuardReport; }
		}

		public ComputeProfile ActiveProfile
		{
			get { return activeProfile ?? SystemGuard.DetectCurrentProfile(false); }
		}

		public string ActiveModelName
		{
			get
			{
				if (!string.IsNullOrWhiteSpace(activeModelName))
				{
					return activeModelName;
				}
				return config != null ? config.CodeModelName : "代码模型";
			}
		}

		public int ActiveContextSize
		{
			get
			{
				if (activeContextSize > 0)
				{
					return activeContextSize;
				}
				return config != null ? config.ContextSize : 8192;
			}
		}

		internal static bool UseLightModel(ComputeProfile profile)
		{
			return profile != null && !profile.IsGpu && profile.Tier == HardwareTier.CpuUltraSafe;
		}

		public bool IsLoading
		{
			get { return isLoading; }
		}

		public bool IsHealthy
		{
			get { return healthy && process != null && !process.HasExited; }
		}

		public bool IsCpuMode
		{
			get { return !string.IsNullOrEmpty(activeBackend) && activeBackend.StartsWith("CPU", StringComparison.OrdinalIgnoreCase); }
		}

		public bool IsDraftActive
		{
			get { return !string.IsNullOrEmpty(activeBackend) && activeBackend.IndexOf("投机加速", StringComparison.Ordinal) >= 0; }
		}

		public bool HasDraftModel
		{
			get { return File.Exists(Path.Combine(root, "models", "draft.gguf")); }
		}

		public void ReenableDraftForSession()
		{
			draftDisabledForSession = false;
		}

		/// <summary>
		/// 投机加速运行异常时一键熔断：屏蔽本次会话草稿模型并自动重启回退至原生 4B 稳定模式，确保随时可用。
		/// 保持本次固定纯 CPU 策略不变，绝不意外切回显卡。
		/// </summary>
		public async Task FallbackToPureMainModelAsync(CancellationToken cancellationToken)
		{
			draftDisabledForSession = true;
			bool keepCpu = forceCpuOnly || IsCpuMode;
			Stop();
			if (keepCpu)
			{
				await EnsureRunningAsync("code", cancellationToken, new List<KeyValuePair<string, string>>()).ConfigureAwait(false);
			}
			else
			{
				await EnsureRunningAsync("code", cancellationToken).ConfigureAwait(false);
			}
		}

		internal static int DetectPhysicalCoreCount()
		{
			return SystemGuard.DetectPhysicalCoreCount();
		}

		public string ActiveBackend
		{
			get { return activeBackend; }
		}

		public string ActiveMode
		{
			get
			{
				return activeMode;
			}
		}

		public int Port
		{
			get
			{
				return port;
			}
		}

		public string ApiKey
		{
			get
			{
				return apiKey;
			}
		}

		public LlamaService(string root, AppConfig config)
		{
			this.root = root;
			this.config = config;
			port = FindAvailablePort(config.Port);
			apiKey = GenerateApiKey();
			processJob = new ProcessJob();
			string envCpu = Environment.GetEnvironmentVariable("AIDESK_FORCE_CPU");
			if (!string.IsNullOrWhiteSpace(envCpu) && (envCpu == "1" || string.Equals(envCpu, "true", StringComparison.OrdinalIgnoreCase)))
			{
				forceCpuOnly = true;
			}
		}

		public async Task EnsureRunningAsync(string mode, CancellationToken cancellationToken)
		{
			await EnsureRunningAsync(mode, cancellationToken, null).ConfigureAwait(false);
		}

		internal bool IsReusableHealthyServer(string mode, bool cpuOnlyRequest, string requestedDevice)
		{
			if (!healthy || process == null || process.HasExited)
			{
				return false;
			}
			if (!string.Equals(activeMode, mode, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			if (cpuOnlyRequest)
			{
				return IsCpuMode;
			}
			if (!string.IsNullOrEmpty(requestedDevice))
			{
				return string.Equals(activeBackend, requestedDevice, StringComparison.OrdinalIgnoreCase);
			}
			return true;
		}

		internal async Task EnsureRunningAsync(string mode, CancellationToken cancellationToken, List<KeyValuePair<string, string>> candidates)
		{
			bool cpuOnlyRequest = forceCpuOnly || (candidates != null && candidates.Count == 0);
			string requestedDevice = (!cpuOnlyRequest && candidates != null && candidates.Count > 0) ? candidates[0].Value : null;
			if (IsReusableHealthyServer(mode, cpuOnlyRequest, requestedDevice))
			{
				return;
			}
			await lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
			isLoading = true;
			try
			{
				if (IsReusableHealthyServer(mode, cpuOnlyRequest, requestedDevice))
				{
					return;
				}
				Stop();
				activeMode = mode;
				if (cpuOnlyRequest)
				{
					forceCpuOnly = true;
				}
				string runtimeDir = Path.Combine(root, "runtime", "llama");
				string serverExe = Path.Combine(runtimeDir, "llama-server.exe");
				if (!File.Exists(serverExe))
				{
					throw new FileNotFoundException("缺少模型运行程序。", serverExe);
				}
				bool isVision = string.Equals(mode, "vision", StringComparison.OrdinalIgnoreCase);
				string modelPath = (isVision ? Path.Combine(root, config.VisionModel) : Path.Combine(root, config.CodeModel));
				if (!File.Exists(modelPath))
				{
					throw new FileNotFoundException("模型文件不完整。", modelPath);
				}
				string logDir = Path.Combine(root, "logs");
				Directory.CreateDirectory(logDir);
				string logFile = Path.Combine(logDir, "llama.log");

				StringBuilder commonArgs = new StringBuilder();
				if (isVision)
				{
					string mmprojPath = Path.Combine(root, config.Mmproj);
					if (!File.Exists(mmprojPath))
					{
						throw new FileNotFoundException("视觉模型文件不完整。", mmprojPath);
					}
					commonArgs.Append("--mmproj \"").Append(mmprojPath).Append("\" ");
					commonArgs.Append("--no-mmproj-offload ");
					commonArgs.Append("--image-min-tokens 1024 ");
				}
				commonArgs.Append("--host 127.0.0.1 --port ").Append(port).Append(' ');
				commonArgs.Append("--api-key ").Append(apiKey).Append(' ');
				commonArgs.Append("--parallel 1 --no-webui --no-warmup --cache-prompt ");

				bool usedCache = false;
				List<KeyValuePair<string, string>> devices;
				if (cpuOnlyRequest)
				{
					devices = new List<KeyValuePair<string, string>>();
				}
				else if (candidates != null)
				{
					devices = new List<KeyValuePair<string, string>>(candidates);
				}
				else
				{
					bool cacheHit = false;
					devices = await Task.Run(delegate
					{
						return DetectGpuCandidatesWithCache(serverExe, runtimeDir, cancellationToken, out cacheHit);
					}, cancellationToken).ConfigureAwait(false);
					usedCache = cacheHit;
				}
				cancellationToken.ThrowIfCancellationRequested();
				if (disposed)
				{
					throw new ObjectDisposedException("LlamaService");
				}
				if (!devices.Exists(delegate(KeyValuePair<string, string> device) { return string.IsNullOrEmpty(device.Key); }))
				{
					devices.Add(new KeyValuePair<string, string>(null, "CPU"));
				}

				string optionalDraftPath = Path.Combine(root, "models", "draft.gguf");
				string optionalLightPath = Path.Combine(root, "models", "qwen2.5-1.5b-instruct-q4_k_m.gguf");
				string primaryModelLabel = isVision ? config.VisionModelName : config.CodeModelName;
				Exception lastError = null;

				for (int i = 0; i < devices.Count; i++)
				{
					cancellationToken.ThrowIfCancellationRequested();
					if (disposed)
					{
						throw new ObjectDisposedException("LlamaService");
					}
					KeyValuePair<string, string> device = devices[i];
					bool isGpu = !string.IsNullOrEmpty(device.Key);
					ComputeProfile profile = SystemGuard.DetectCurrentProfile(isGpu);
					bool tryLightFirst = !isGpu && !isVision && UseLightModel(profile) && File.Exists(optionalLightPath);
					bool hasDraftModel = !isGpu && !isVision && !tryLightFirst && !draftDisabledForSession && profile.AllowDraftModel && File.Exists(optionalDraftPath);

					// GPU 先试 FA + KV Q8_0，失败降级兼容模式；纯 CPU 极低配存在候选轻量模型时先试轻量，失败回退 4B；常规 CPU 有草稿则先试投机，失败回退 4B
					int maxAttempts = isGpu ? 2 : ((tryLightFirst || hasDraftModel) ? 2 : 1);
					for (int attempt = 0; attempt < maxAttempts; attempt++)
					{
						cancellationToken.ThrowIfCancellationRequested();
						if (disposed)
						{
							throw new ObjectDisposedException("LlamaService");
						}
						Stop();
						activeMode = mode;
						activeProfile = profile;
						bool useLightThisAttempt = !isGpu && tryLightFirst && attempt == 0;
						string attemptModelPath = useLightThisAttempt ? optionalLightPath : modelPath;
						string attemptModelLabel = useLightThisAttempt ? "Qwen2.5 1.5B 轻量" : primaryModelLabel;
						int effectiveCtx = isGpu ? config.ContextSize : Math.Min(config.ContextSize, profile.MaxContextSize);

						activeModelName = attemptModelLabel;
						activeContextSize = effectiveCtx;
						activeBackend = isGpu ? device.Value : profile.TierLabel;

						StringBuilder arguments = new StringBuilder();
						arguments.Append("--model \"").Append(attemptModelPath).Append("\" ");
						arguments.Append(commonArgs.ToString());
						if (isGpu)
						{
							arguments.Append("--ctx-size ").Append(effectiveCtx).Append(' ');
							arguments.Append("--batch-size ").Append(profile.BatchSize).Append(" --ubatch-size ").Append(profile.UbatchSize).Append(' ');
							arguments.Append("--threads ").Append(profile.DecodeThreads).Append(' ');
							arguments.Append("--threads-batch ").Append(profile.BatchThreads).Append(' ');
							arguments.Append("--device ").Append(device.Key).Append(" --gpu-layers all ");
							if (attempt == 0)
							{
								arguments.Append("--flash-attn auto --fit off -ctk q8_0 -ctv q8_0 ");
							}
						}
						else
						{
							arguments.Append("--device none --gpu-layers 0 ");
							arguments.Append("--ctx-size ").Append(effectiveCtx).Append(' ');
							arguments.Append("--batch-size ").Append(profile.BatchSize).Append(" --ubatch-size ").Append(profile.UbatchSize).Append(' ');
							arguments.Append("--threads ").Append(profile.DecodeThreads).Append(' ');
							arguments.Append("--threads-batch ").Append(profile.BatchThreads).Append(' ');
							arguments.Append("--flash-attn off ");
							if (attempt == 0 && hasDraftModel)
							{
								arguments.Append("--model-draft \"").Append(optionalDraftPath).Append("\" --device-draft none --gpu-layers-draft 0 --draft-max 8 ");
								activeBackend = profile.TierLabel + " · 投机加速";
							}
						}
						arguments.Append("--log-file \"").Append(logFile).Append("\" ");

						try
						{
							StartProcess(serverExe, runtimeDir, arguments.ToString(), profile);
							await WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
							return;
						}
						catch (OperationCanceledException)
						{
							Stop();
							throw;
						}
						catch (Exception ex)
						{
							Stop();
							lastError = ex;
							if (isGpu && usedCache)
							{
								InvalidateGpuCache();
								usedCache = false;
							}
							if (!isGpu && attempt >= maxAttempts - 1)
							{
								throw;
							}
						}
					}
				}
				throw lastError ?? new InvalidOperationException("无法启动本地模型。");
			}
			finally
			{
				isLoading = false;
				try { lifecycleLock.Release(); } catch { }
			}
		}

		/// <summary>
		/// 后台静默预热固定 System Prompt 的 KV Cache 前缀，让用户首次提问接近 0 等待。
		/// </summary>
		public async Task WarmupPromptCacheAsync(string systemPrompt, CancellationToken cancellationToken)
		{
			if (!IsHealthy || string.IsNullOrWhiteSpace(systemPrompt))
			{
				return;
			}
			try
			{
				using (HttpClient http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(25) })
				using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + port + "/v1/chat/completions"))
				{
					if (!string.IsNullOrEmpty(apiKey))
					{
						req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
					}
					string escapedSys = systemPrompt.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n");
					string body = "{\"messages\":[{\"role\":\"system\",\"content\":\"" + escapedSys + "\"},{\"role\":\"user\",\"content\":\"ok\"}],\"max_tokens\":1,\"temperature\":0,\"cache_prompt\":true,\"stream\":false}";
					req.Content = new StringContent(body, Encoding.UTF8, "application/json");
					using (HttpResponseMessage resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false))
					{
						// 预热完成，忽略返回正文
					}
				}
			}
			catch
			{
			}
		}

		private void StartProcess(string server, string workingDirectory, string arguments, ComputeProfile profile)
		{
			ProcessStartInfo startInfo = new ProcessStartInfo
			{
				FileName = server,
				Arguments = arguments,
				WorkingDirectory = workingDirectory,
				UseShellExecute = false,
				CreateNoWindow = true,
				WindowStyle = ProcessWindowStyle.Hidden
			};
			// 禁用 Vulkan Cooperative Matrix，避免部分 NVIDIA/AMD 驱动在 Prefill 阶段出现数值精度损坏与读错 Token
			startInfo.EnvironmentVariables["GGML_VK_DISABLE_COOPMAT"] = "1";
			startInfo.EnvironmentVariables["GGML_VK_DISABLE_COOPMAT2"] = "1";
			process = Process.Start(startInfo);
			if (process == null)
			{
				throw new InvalidOperationException("无法启动本地模型进程。");
			}
			// 通过内核 Job Object 硬性 CPU 封顶与优先级倒挂，彻底杜绝纯 CPU 低配电脑满载假死
			lastGuardReport = SystemGuard.ApplyProcessGuard(process, processJob, profile, false);
			string runDirectory = Path.Combine(root, "run");
			Directory.CreateDirectory(runDirectory);
			WritePidFile(Path.Combine(runDirectory, "server.pid"), process.Id);
		}

		private List<KeyValuePair<string, string>> DetectGpuCandidatesWithCache(string server, string workingDirectory, CancellationToken cancellationToken, out bool fromCache)
		{
			fromCache = false;
			cancellationToken.ThrowIfCancellationRequested();
			string cachePath = Path.Combine(root, "run", "gpu-devices.cache");
			string signature = BuildBinarySignature(server);
			try
			{
				if (File.Exists(cachePath))
				{
					string[] lines = File.ReadAllLines(cachePath, Encoding.UTF8);
					if (lines.Length >= 1 && string.Equals(lines[0], signature, StringComparison.Ordinal))
					{
						List<KeyValuePair<string, string>> cached = new List<KeyValuePair<string, string>>();
						for (int i = 1; i < lines.Length; i++)
						{
							int tab = lines[i].IndexOf('\t');
							if (tab > 0)
							{
								cached.Add(new KeyValuePair<string, string>(lines[i].Substring(0, tab), lines[i].Substring(tab + 1)));
							}
						}
						fromCache = true;
						return cached;
					}
				}
			}
			catch
			{
			}

			List<KeyValuePair<string, string>> detected = DetectGpuCandidates(server, workingDirectory, cancellationToken);
			try
			{
				string runDir = Path.Combine(root, "run");
				Directory.CreateDirectory(runDir);
				List<string> outLines = new List<string>();
				outLines.Add(signature);
				foreach (KeyValuePair<string, string> item in detected)
				{
					outLines.Add(item.Key + "\t" + item.Value);
				}
				File.WriteAllLines(cachePath, outLines.ToArray(), new UTF8Encoding(false));
			}
			catch
			{
			}
			return detected;
		}

		private void InvalidateGpuCache()
		{
			try
			{
				string cachePath = Path.Combine(root, "run", "gpu-devices.cache");
				if (File.Exists(cachePath))
				{
					File.Delete(cachePath);
				}
			}
			catch
			{
			}
		}

		private static string BuildBinarySignature(string serverPath)
		{
			try
			{
				FileInfo info = new FileInfo(serverPath);
				return info.Length + "|" + info.LastWriteTimeUtc.Ticks + "|" + Environment.MachineName;
			}
			catch
			{
				return Environment.MachineName;
			}
		}

		private List<KeyValuePair<string, string>> DetectGpuCandidates(string server, string workingDirectory, CancellationToken cancellationToken)
		{
			try
			{
				cancellationToken.ThrowIfCancellationRequested();
				ProcessStartInfo startInfo = new ProcessStartInfo
				{
					FileName = server,
					Arguments = "--list-devices",
					WorkingDirectory = workingDirectory,
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true
				};
				using (Process probe = Process.Start(startInfo))
				{
					if (probe == null)
					{
						return new List<KeyValuePair<string, string>>();
					}
					processJob.Assign(probe);
					Task<string> outTask = probe.StandardOutput.ReadToEndAsync();
					Task<string> errTask = probe.StandardError.ReadToEndAsync();
					using (cancellationToken.Register(delegate
					{
						try
						{
							if (!probe.HasExited)
							{
								probe.Kill();
							}
						}
						catch
						{
						}
					}))
					{
						if (!probe.WaitForExit(30000))
						{
							try { probe.Kill(); } catch { }
							return new List<KeyValuePair<string, string>>();
						}
					}
					cancellationToken.ThrowIfCancellationRequested();
					string output = outTask.GetAwaiter().GetResult() + "\n" + errTask.GetAwaiter().GetResult();
					return probe.HasExited && probe.ExitCode == 0 ? SelectGpuCandidates(output) : new List<KeyValuePair<string, string>>();
				}
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch
			{
				return new List<KeyValuePair<string, string>>();
			}
		}

		internal static List<KeyValuePair<string, string>> SelectGpuCandidates(string output)
		{
			List<KeyValuePair<string, string>> nvidia = new List<KeyValuePair<string, string>>();
			List<KeyValuePair<string, string>> amd = new List<KeyValuePair<string, string>>();
			foreach (string line in (output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
			{
				int separator = line.IndexOf(':');
				if (separator < 0 || !line.Substring(0, separator).Trim().StartsWith("Vulkan", StringComparison.Ordinal))
				{
					continue;
				}
				string id = line.Substring(0, separator).Trim();
				if (line.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					nvidia.Add(new KeyValuePair<string, string>(id, "NVIDIA GPU"));
				}
				else if (line.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					amd.Add(new KeyValuePair<string, string>(id, "AMD GPU"));
				}
			}
			nvidia.AddRange(amd);
			return nvidia;
		}

		private async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
		{
			using (HttpClient client = new HttpClient(new HttpClientHandler
			{
				UseProxy = false
			}))
			{
				client.Timeout = TimeSpan.FromSeconds(2.0);
				client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
				string endpoint = "http://127.0.0.1:" + port + "/health";
				DateTime deadline = DateTime.UtcNow.AddMinutes(6.0);
				int attempt = 0;
				while (DateTime.UtcNow < deadline)
				{
					cancellationToken.ThrowIfCancellationRequested();
					if (process == null || process.HasExited)
					{
						throw new InvalidOperationException("模型进程提前退出。请查看 logs\\llama.log。");
					}
					try
					{
						using (HttpResponseMessage httpResponseMessage = await client.GetAsync(endpoint).ConfigureAwait(false))
						{
							if (httpResponseMessage.IsSuccessStatusCode)
							{
								healthy = true;
								return;
							}
						}
					}
					catch (HttpRequestException)
					{
					}
					catch (TaskCanceledException)
					{
					}
					attempt++;
					int delayMs = (attempt <= 20) ? 50 : 150;
					await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
				}
			}
			Stop();
			throw new TimeoutException("模型加载超过 6 分钟，已停止。请检查内存和日志。");
		}

		private static string GenerateApiKey()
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

		private static int FindAvailablePort(int preferred)
		{
			int num = ((preferred > 0 && preferred <= 65535) ? preferred : 18082);
			for (int i = num; i <= Math.Min(65535, num + 100); i++)
			{
				TcpListener tcpListener = new TcpListener(IPAddress.Loopback, i);
				try
				{
					tcpListener.Start();
					return i;
				}
				catch (SocketException)
				{
				}
				finally
				{
					tcpListener.Stop();
				}
			}
			throw new InvalidOperationException("没有可用的本机模型端口，请关闭不再使用的模型程序后重试。");
		}

		public void Stop()
		{
			activeMode = null;
			healthy = false;
			if (process == null)
			{
				return;
			}
			try
			{
				if (!process.HasExited)
				{
					process.Kill();
					process.WaitForExit(5000);
				}
			}
			catch
			{
			}
			finally
			{
				process.Dispose();
				process = null;
				string path = Path.Combine(root, "run", "server.pid");
				if (File.Exists(path))
				{
					try
					{
						File.Delete(path);
					}
					catch
					{
					}
				}
			}
		}

		private static void WritePidFile(string path, int pid)
		{
			for (int i = 0; i < 20; i++)
			{
				try
				{
					File.WriteAllText(path, pid.ToString());
					break;
				}
				catch (IOException)
				{
					Thread.Sleep(100);
				}
			}
		}

		public void Dispose()
		{
			if (!disposed)
			{
				disposed = true;
				Stop();
				processJob.Dispose();
			}
		}
	}
}
