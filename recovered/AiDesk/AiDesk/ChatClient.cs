using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AiDesk
{
	internal sealed class StreamStats
	{
		public long FirstTokenMs { get; set; }

		public long TotalMs { get; set; }

		public int CompletionTokens { get; set; }

		public bool TruncatedByLoopGuard { get; set; }

		public string FinishReason { get; set; }

		public bool SawDone { get; set; }

		public bool InvalidStream { get; set; }

		public double TokensPerSecond
		{
			get
			{
				if (CompletionTokens <= 0 || TotalMs <= 0)
				{
					return 0.0;
				}
				double genSec = Math.Max(0.001, (TotalMs - FirstTokenMs) / 1000.0);
				return CompletionTokens / genSec;
			}
		}
	}

	internal sealed class ChatClient
	{
		private readonly int port;

		private readonly int maxTokens;

		public int MaxTokensOverride { get; set; }

		private readonly string apiKey;

		private readonly HttpClient client = new HttpClient(new HttpClientHandler
		{
			UseProxy = false
		})
		{
			Timeout = Timeout.InfiniteTimeSpan
		};

		public ChatClient(int port, int maxTokens)
			: this(port, maxTokens, null)
		{
		}

		public ChatClient(int port, int maxTokens, string apiKey)
		{
			this.port = port;
			this.maxTokens = ((maxTokens <= 0) ? 768 : maxTokens);
			this.apiKey = apiKey;
		}

		public Task<StreamStats> StreamAsync(IList<Dictionary<string, object>> messages, IEnumerable<string> imagePaths, Action<string> onText, Action<string> onReasoning, CancellationToken cancellationToken)
		{
			return StreamAsync(messages, imagePaths, 0.2, onText, onReasoning, cancellationToken, 0);
		}

		public Task<StreamStats> StreamAsync(IList<Dictionary<string, object>> messages, IEnumerable<string> imagePaths, double temperature, Action<string> onText, Action<string> onReasoning, CancellationToken cancellationToken)
		{
			return StreamAsync(messages, imagePaths, temperature, onText, onReasoning, cancellationToken, 0);
		}

		public async Task<StreamStats> StreamAsync(IList<Dictionary<string, object>> messages, IEnumerable<string> imagePaths, double temperature, Action<string> onText, Action<string> onReasoning, CancellationToken cancellationToken, int outputLimit)
		{
			int effectiveOutputLimit = (outputLimit > 0) ? outputLimit : ((MaxTokensOverride > 0) ? MaxTokensOverride : maxTokens);
			JavaScriptSerializer serializer = new JavaScriptSerializer
			{
				MaxJsonLength = 67108864
			};
			Dictionary<string, object> payload = new Dictionary<string, object>
			{
				{ "messages", messages },
				{ "stream", true },
				{ "temperature", temperature },
				{ "top_p", 0.85 },
				{ "min_p", 0.05 },
				{ "top_k", 20 },
				{ "repeat_penalty", 1.0 },
				{ "presence_penalty", 0.0 },
				{ "cache_prompt", true },
				{ "max_tokens", effectiveOutputLimit },
				{
					"stream_options",
					new Dictionary<string, object> { { "include_usage", true } }
				}
			};
			List<string> list = ((imagePaths != null) ? imagePaths.ToList() : null);
			if (list != null && list.Count > 0)
			{
				List<object> list2 = new List<object>();
				foreach (string item in list)
				{
					FileInfo fileInfo = new FileInfo(item);
					if (fileInfo.Length > 10485760)
					{
						throw new InvalidOperationException("单张图片超过 10MB，请缩小后再发送。");
					}
					string mime;
					switch (fileInfo.Extension.ToLowerInvariant())
					{
					default:
						mime = "image/png";
						break;
					case ".bmp":
						mime = "image/bmp";
						break;
					case ".gif":
						mime = "image/gif";
						break;
					case ".jpg":
					case ".jpeg":
						mime = "image/jpeg";
						break;
					}
					list2.Add(new Dictionary<string, object>
					{
						{ "type", "image_url" },
						{
							"image_url",
							new Dictionary<string, object>
							{
								{
									"url",
									"data:" + mime + ";base64," + Convert.ToBase64String(File.ReadAllBytes(item))
								}
							}
						}
					});
				}
				list2.Add(new Dictionary<string, object>
				{
					{ "type", "text" },
					{
						"text",
						messages[messages.Count - 1]["content"]
					}
				});
				messages[messages.Count - 1]["content"] = list2;
			}

			StreamStats stats = new StreamStats();
			Stopwatch sw = Stopwatch.StartNew();
			bool gotFirstToken = false;
			int chunkCount = 0;
			StringBuilder loopWindow = new StringBuilder(512);

			using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + port + "/v1/chat/completions"))
			{
				if (!string.IsNullOrEmpty(apiKey))
				{
					request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
				}
				request.Content = new StringContent(serializer.Serialize(payload), Encoding.UTF8, "application/json");
				using (HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
				{
					if (!response.IsSuccessStatusCode)
					{
						string errBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
						throw new InvalidOperationException("模型请求失败（HTTP " + (int)response.StatusCode + "）。" + errBody);
					}
					using (cancellationToken.Register(response.Dispose))
					{
						using (Stream stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
						{
							using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
							{
								while (true)
								{
									cancellationToken.ThrowIfCancellationRequested();
									string line;
									try
									{
										line = await reader.ReadLineAsync().ConfigureAwait(false);
									}
									catch (Exception)
									{
										if (cancellationToken.IsCancellationRequested)
										{
											throw new OperationCanceledException(cancellationToken);
										}
										throw;
									}
									if (line == null)
									{
										break;
									}
									if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal))
									{
										continue;
									}
									string data = line.Substring(5).Trim();
									if (data == "[DONE]")
									{
										stats.SawDone = true;
										break;
									}
									string deltaText;
									bool reasoning;
									int usageCompletionTokens;
									string finishReason;
									bool parseError;
									if (TryParseSseDataFrame(serializer, data, out deltaText, out reasoning, out usageCompletionTokens, out finishReason, out parseError))
									{
										if (!string.IsNullOrEmpty(finishReason))
										{
											if (!string.IsNullOrEmpty(stats.FinishReason) && !string.Equals(stats.FinishReason, finishReason, StringComparison.OrdinalIgnoreCase))
											{
												stats.InvalidStream = true;
											}
											stats.FinishReason = finishReason;
										}
										if (usageCompletionTokens > 0)
										{
											stats.CompletionTokens = usageCompletionTokens;
										}
										if (!string.IsNullOrEmpty(deltaText))
										{
											if (!gotFirstToken)
											{
												gotFirstToken = true;
												stats.FirstTokenMs = sw.ElapsedMilliseconds;
											}
											chunkCount++;
											if (reasoning && onReasoning != null)
											{
												onReasoning(deltaText);
											}
											else if (!reasoning)
											{
												onText(deltaText);
												loopWindow.Append(deltaText);
												if (loopWindow.Length > 600)
												{
													loopWindow.Remove(0, loopWindow.Length - 480);
												}
												if (chunkCount >= 40 && chunkCount % 12 == 0 && HasTailRepetitionLoop(loopWindow.ToString()))
												{
													stats.TruncatedByLoopGuard = true;
													break;
												}
											}
										}
									}
									else if (parseError)
									{
										stats.InvalidStream = true;
									}
								}
							}
						}
					}
				}
			}

			sw.Stop();
			stats.TotalMs = sw.ElapsedMilliseconds;
			if (stats.CompletionTokens <= 0)
			{
				stats.CompletionTokens = chunkCount;
			}
			return stats;
		}

		/// <summary>
		/// 流式复读滑动窗口熔断器：若末尾出现 3 次连续完全相同的 30~120 字符循环块，立即熔断止损。
		/// </summary>
		internal static bool HasTailRepetitionLoop(string tail)
		{
			if (string.IsNullOrEmpty(tail) || tail.Length < 105)
			{
				return false;
			}
			int maxPeriod = Math.Min(120, tail.Length / 3);
			for (int p = 32; p <= maxPeriod; p++)
			{
				int len = tail.Length;
				bool match = true;
				for (int i = 0; i < p; i++)
				{
					char c1 = tail[len - 1 - i];
					if (c1 != tail[len - 1 - p - i] || c1 != tail[len - 1 - 2 * p - i])
					{
						match = false;
						break;
					}
				}
				if (match)
				{
					string seg = tail.Substring(len - p, p).Trim();
					if (seg.Length >= 20)
					{
						return true;
					}
				}
			}
			return false;
		}

		/// <summary>
		/// 唯一动作执行门禁：只有收到明确正常结束信号（stop + [DONE]）、无取消、无熔断、无协议损坏，才允许执行本地工具或文件写入动作。
		/// </summary>
		internal static bool CanApplyActions(StreamStats stats, bool cancelled)
		{
			if (stats == null || cancelled || stats.TruncatedByLoopGuard || stats.InvalidStream || !stats.SawDone)
			{
				return false;
			}
			return string.Equals(stats.FinishReason, "stop", StringComparison.OrdinalIgnoreCase);
		}

		private static bool TryReadChunk(JavaScriptSerializer serializer, string json, out string text, out bool reasoning, out int completionTokens, out string finishReason)
		{
			bool parseError;
			return TryParseSseDataFrame(serializer, json, out text, out reasoning, out completionTokens, out finishReason, out parseError);
		}

		internal static bool TryParseSseDataFrame(JavaScriptSerializer serializer, string json, out string text, out bool reasoning, out int completionTokens, out string finishReason, out bool parseError)
		{
			text = null;
			reasoning = false;
			completionTokens = 0;
			finishReason = null;
			parseError = false;
			try
			{
				Dictionary<string, object> root = serializer.DeserializeObject(json) as Dictionary<string, object>;
				if (root == null)
				{
					parseError = true;
					return false;
				}
				object usageObj;
				if (root.TryGetValue("usage", out usageObj))
				{
					Dictionary<string, object> usageDict = usageObj as Dictionary<string, object>;
					object ctObj;
					if (usageDict != null && usageDict.TryGetValue("completion_tokens", out ctObj) && ctObj != null)
					{
						int parsed;
						if (int.TryParse(ctObj.ToString(), out parsed))
						{
							completionTokens = parsed;
						}
					}
				}
				object choicesObj;
				if (!root.TryGetValue("choices", out choicesObj))
				{
					return completionTokens > 0;
				}
				object[] choices = choicesObj as object[];
				if (choices == null || choices.Length == 0)
				{
					return completionTokens > 0;
				}
				Dictionary<string, object> first = choices[0] as Dictionary<string, object>;
				if (first == null)
				{
					return completionTokens > 0;
				}
				object frObj;
				if (first.TryGetValue("finish_reason", out frObj) && frObj != null)
				{
					string fr = frObj.ToString();
					if (!string.IsNullOrEmpty(fr))
					{
						finishReason = fr;
					}
				}
				object deltaObj;
				if (!first.TryGetValue("delta", out deltaObj))
				{
					return completionTokens > 0 || !string.IsNullOrEmpty(finishReason);
				}
				Dictionary<string, object> delta = deltaObj as Dictionary<string, object>;
				if (delta == null)
				{
					return completionTokens > 0 || !string.IsNullOrEmpty(finishReason);
				}
				object contentObj;
				if (delta.TryGetValue("content", out contentObj) && contentObj != null && !string.IsNullOrEmpty(contentObj.ToString()))
				{
					text = contentObj.ToString();
					return true;
				}
				if (delta.TryGetValue("reasoning_content", out contentObj) && contentObj != null && !string.IsNullOrEmpty(contentObj.ToString()))
				{
					text = contentObj.ToString();
					reasoning = true;
					return true;
				}
				return completionTokens > 0 || !string.IsNullOrEmpty(finishReason);
			}
			catch
			{
				parseError = true;
			}
			return false;
		}
	}
}
