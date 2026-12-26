using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace AiDesk
{
	internal sealed class ConversationSearchHit
	{
		public string SessionId;
		public string SessionTitle;
		public string Role;
		public string Snippet;
		public string FullContent;
		public string UpdatedAt;
	}

	internal static class ConversationStore
	{
		private const int MaxMessages = 60;

		private const int MaxCharacters = 40000;

		private const int MaxSessions = 30;

		public static StoredConversation Load(string root, string mode)
		{
			return Load(root, mode, ListSessions(root));
		}

		internal static StoredConversation Load(string root, string mode, List<StoredConversation> preloadedSessions)
		{
			List<StoredConversation> sessions = preloadedSessions ?? ListSessions(root);
			if (sessions.Count > 0)
			{
				return sessions[0];
			}
			string legacyPath = PathFor(root, mode);
			if (File.Exists(legacyPath))
			{
				StoredConversation legacy = TryLoadFile(legacyPath, mode);
				if (legacy != null && legacy.Messages.Count > 0)
				{
					Save(root, legacy);
					return legacy;
				}
			}
			return new StoredConversation { Mode = mode };
		}

		public static List<StoredConversation> ListSessions(string root)
		{
			List<StoredConversation> list = new List<StoredConversation>();
			string dir = SessionsDir(root);
			if (!Directory.Exists(dir))
			{
				return list;
			}
			string[] files = Directory.GetFiles(dir, "*.json");
			foreach (string file in files)
			{
				StoredConversation conv = TryLoadFile(file, "code");
				if (conv != null)
				{
					if (string.IsNullOrWhiteSpace(conv.Id))
					{
						conv.Id = Path.GetFileNameWithoutExtension(file);
					}
					list.Add(conv);
				}
			}
			list.Sort(delegate(StoredConversation a, StoredConversation b)
			{
				return string.CompareOrdinal(b.UpdatedAt ?? "", a.UpdatedAt ?? "");
			});
			return list;
		}

		private static StoredConversation TryLoadFile(string path, string mode)
		{
			try
			{
				StoredConversation conv = new JavaScriptSerializer { MaxJsonLength = 67108864 }.Deserialize<StoredConversation>(File.ReadAllText(path, Encoding.UTF8));
				if (conv == null)
				{
					return null;
				}
				conv.Mode = mode;
				if (conv.Messages == null)
				{
					conv.Messages = new List<StoredMessage>();
				}
				if (string.IsNullOrWhiteSpace(conv.Id))
				{
					conv.Id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
				}
				RefreshTitle(conv);
				Trim(conv);
				return conv;
			}
			catch
			{
				return null;
			}
		}

		private static readonly object AsyncSaveLock = new object();
		private static long globalSaveSeq;
		private static readonly Dictionary<string, long> LatestSessionSaveSeq = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
		private static int pendingSaveCount;
		private static readonly System.Threading.ManualResetEventSlim AllSavesIdle = new System.Threading.ManualResetEventSlim(true);

		/// <summary>
		/// 后台顺序异步原子保存会话：
		/// 1. 为每次保存分配单调递增序号，保证旧快照绝不会覆盖新快照；
		/// 2. 追踪挂起保存计数，配合 FlushPendingSaves 在关窗退出前确保最后一轮完整落盘。
		/// </summary>
		public static void SaveBackground(string root, StoredConversation conversation)
		{
			if (conversation == null || string.IsNullOrWhiteSpace(root))
			{
				return;
			}
			if (string.IsNullOrWhiteSpace(conversation.Id))
			{
				conversation.Id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
			}
			conversation.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
			RefreshTitle(conversation);
			Trim(conversation);
			string snapshotJson = new JavaScriptSerializer { MaxJsonLength = 67108864 }.Serialize(conversation);
			string sessionId = SanitizeId(conversation.Id);
			long seq = System.Threading.Interlocked.Increment(ref globalSaveSeq);
			lock (LatestSessionSaveSeq)
			{
				LatestSessionSaveSeq[sessionId] = seq;
				pendingSaveCount++;
				AllSavesIdle.Reset();
			}
			System.Threading.Tasks.Task.Run(delegate
			{
				try
				{
					lock (AsyncSaveLock)
					{
						long latest;
						lock (LatestSessionSaveSeq)
						{
							latest = LatestSessionSaveSeq.TryGetValue(sessionId, out latest) ? latest : seq;
						}
						if (seq < latest)
						{
							return;
						}
						try
						{
							string dir = SessionsDir(root);
							Directory.CreateDirectory(dir);
							string target = Path.Combine(dir, sessionId + ".json");
							string temp = target + "." + seq + ".tmp";
							File.WriteAllText(temp, snapshotJson, Encoding.UTF8);
							if (File.Exists(target))
							{
								File.Replace(temp, target, null);
							}
							else
							{
								File.Move(temp, target);
							}
							PruneOldSessions(root);
						}
						catch
						{
						}
					}
				}
				finally
				{
					lock (LatestSessionSaveSeq)
					{
						pendingSaveCount = Math.Max(0, pendingSaveCount - 1);
						if (pendingSaveCount == 0)
						{
							AllSavesIdle.Set();
						}
					}
				}
			});
		}

		/// <summary>
		/// 等待所有后台异步保存完成，避免用户刚发完/直答后立刻关闭窗口导致最后一条记录丢失。
		/// </summary>
		public static bool FlushPendingSaves(int timeoutMs)
		{
			try
			{
				return AllSavesIdle.Wait(Math.Max(100, timeoutMs));
			}
			catch
			{
				return false;
			}
		}

		public static void Save(string root, StoredConversation conversation)
		{
			if (conversation == null)
			{
				return;
			}
			if (string.IsNullOrWhiteSpace(conversation.Id))
			{
				conversation.Id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
			}
			conversation.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
			RefreshTitle(conversation);
			Trim(conversation);

			string dir = SessionsDir(root);
			Directory.CreateDirectory(dir);
			string contents = new JavaScriptSerializer { MaxJsonLength = 67108864 }.Serialize(conversation);
			string target = Path.Combine(dir, SanitizeId(conversation.Id) + ".json");
			string temp = target + ".tmp";
			File.WriteAllText(temp, contents, Encoding.UTF8);
			if (File.Exists(target))
			{
				File.Replace(temp, target, null);
			}
			else
			{
				File.Move(temp, target);
			}
			PruneOldSessions(root);
		}

		public static void DeleteSession(string root, string id)
		{
			if (string.IsNullOrWhiteSpace(id))
			{
				return;
			}
			string path = Path.Combine(SessionsDir(root), SanitizeId(id) + ".json");
			if (File.Exists(path))
			{
				try { File.Delete(path); } catch { }
			}
		}

		public static void Clear(string root, string mode)
		{
			string path = PathFor(root, mode);
			if (File.Exists(path))
			{
				File.Delete(path);
			}
		}

		public static string ExportMarkdown(StoredConversation conversation)
		{
			StringBuilder sb = new StringBuilder();
			sb.Append("# ").Append(string.IsNullOrWhiteSpace(conversation.Title) ? "AiDesk 对话记录" : conversation.Title).AppendLine();
			sb.AppendLine();
			if (conversation != null && conversation.Messages != null)
			{
				foreach (StoredMessage msg in conversation.Messages)
				{
					bool isAssistant = string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase);
					sb.AppendLine(isAssistant ? "## 助手" : "## 你");
					sb.AppendLine();
					sb.AppendLine(msg.Content ?? "");
					if (!string.IsNullOrWhiteSpace(msg.Attachment))
					{
						sb.AppendLine();
						sb.AppendLine("<details><summary>附件内容</summary>");
						sb.AppendLine();
						sb.AppendLine(msg.Attachment);
						sb.AppendLine();
						sb.AppendLine("</details>");
					}
					sb.AppendLine();
				}
			}
			return sb.ToString();
		}

		public static void CleanupTempFiles(string root, int maxAgeDays)
		{
			DateTime cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, maxAgeDays));
			string[] dirs = new string[]
			{
				Path.Combine(root, "data", "clipboard"),
				Path.Combine(root, "data", "ocr-cache")
			};
			foreach (string dir in dirs)
			{
				if (!Directory.Exists(dir))
				{
					continue;
				}
				try
				{
					foreach (string file in Directory.GetFiles(dir))
					{
						try
						{
							if (File.GetLastWriteTimeUtc(file) < cutoff)
							{
								File.Delete(file);
							}
						}
						catch
						{
						}
					}
				}
				catch
				{
				}
			}
		}

		private static void RefreshTitle(StoredConversation conv)
		{
			if (conv.Messages == null || conv.Messages.Count == 0)
			{
				conv.Title = "新对话";
				return;
			}
			foreach (StoredMessage msg in conv.Messages)
			{
				if (!string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(msg.Content))
				{
					string firstLine = msg.Content.Replace("\r\n", "\n").Split('\n')[0].Trim();
					if (firstLine.Length > 36)
					{
						firstLine = firstLine.Substring(0, 36) + "...";
					}
					conv.Title = firstLine;
					return;
				}
			}
			conv.Title = "新对话";
		}

		private static void PruneOldSessions(string root)
		{
			try
			{
				string dir = SessionsDir(root);
				if (!Directory.Exists(dir))
				{
					return;
				}
				// 快速短路：未超 30 个会话时不反序列化任何 JSON
				if (Directory.GetFiles(dir, "*.json").Length <= MaxSessions)
				{
					return;
				}
				List<StoredConversation> all = ListSessions(root);
				for (int i = MaxSessions; i < all.Count; i++)
				{
					DeleteSession(root, all[i].Id);
				}
			}
			catch
			{
			}
		}

		private static string SanitizeId(string id)
		{
			StringBuilder sb = new StringBuilder(id.Length);
			for (int i = 0; i < id.Length; i++)
			{
				char c = id[i];
				if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
				{
					sb.Append(c);
				}
			}
			return sb.Length > 0 ? sb.ToString() : "default";
		}

		private static string SessionsDir(string root)
		{
			return Path.Combine(root, "data", "sessions");
		}

		private static string PathFor(string root, string mode)
		{
			return Path.Combine(root, "data", string.Equals(mode, "vision", StringComparison.OrdinalIgnoreCase) ? "conversation-vision.json" : "conversation-code.json");
		}

		private static void Trim(StoredConversation conversation)
		{
			if (conversation.Messages.Count > MaxMessages)
			{
				conversation.Messages.RemoveRange(0, conversation.Messages.Count - MaxMessages);
			}
			int total = 0;
			for (int i = conversation.Messages.Count - 1; i >= 0; i--)
			{
				StoredMessage msg = conversation.Messages[i];
				int len = (msg.Content != null) ? msg.Content.Length : 0;
				if (msg.AttachmentType != "image" && msg.Attachment != null)
				{
					len += msg.Attachment.Length;
				}
				if (total + len > MaxCharacters)
				{
					conversation.Messages.RemoveRange(0, i + 1);
					break;
				}
				total += len;
			}
		}

		/// <summary>
		/// 跨全部历史会话全文关键词检索（大小写不敏感），返回含上下文摘要的命中列表。
		/// </summary>
		public static List<ConversationSearchHit> SearchSessions(string root, string keyword)
		{
			List<ConversationSearchHit> hits = new List<ConversationSearchHit>();
			List<StoredConversation> sessions = ListSessions(root);
			string kw = (keyword ?? "").Trim();
			foreach (StoredConversation conv in sessions)
			{
				if (conv == null || conv.Messages == null || conv.Messages.Count == 0) continue;
				if (string.IsNullOrEmpty(kw))
				{
					StoredMessage first = conv.Messages[0];
					string txt = (first.Content ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
					hits.Add(new ConversationSearchHit
					{
						SessionId = conv.Id,
						SessionTitle = conv.Title ?? "新对话",
						Role = first.Role ?? "user",
						Snippet = txt.Length > 48 ? (txt.Substring(0, 48) + "...") : txt,
						FullContent = ExportMarkdown(conv),
						UpdatedAt = conv.UpdatedAt ?? ""
					});
					continue;
				}
				foreach (StoredMessage msg in conv.Messages)
				{
					string content = msg.Content ?? "";
					int pos = content.IndexOf(kw, StringComparison.OrdinalIgnoreCase);
					if (pos < 0) continue;
					int s0 = Math.Max(0, pos - 16);
					int len = Math.Min(64, content.Length - s0);
					string snip = content.Substring(s0, len).Replace("\r", " ").Replace("\n", " ").Trim();
					if (s0 > 0) snip = "..." + snip;
					if (s0 + len < content.Length) snip = snip + "...";
					hits.Add(new ConversationSearchHit
					{
						SessionId = conv.Id,
						SessionTitle = conv.Title ?? "新对话",
						Role = msg.Role ?? "user",
						Snippet = snip,
						FullContent = content,
						UpdatedAt = conv.UpdatedAt ?? ""
					});
					if (hits.Count >= 80) return hits;
				}
			}
			return hits;
		}

		/// <summary>
		/// 导出带暗色代码块、卡片排版与打印样式的自包含离线 HTML 复习笔记。
		/// </summary>
		public static string ExportToPrettyHtml(StoredConversation conv)
		{
			string title = (conv != null && !string.IsNullOrWhiteSpace(conv.Title)) ? conv.Title : "AiDesk 复习笔记";
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("<!DOCTYPE html>");
			sb.AppendLine("<html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
			sb.Append("<title>").Append(HtmlEsc(title)).AppendLine(" - AiDesk 笔记</title>");
			sb.AppendLine("<style>");
			sb.AppendLine("body{font-family:'Microsoft YaHei UI',system-ui,sans-serif;background:#f5f7fa;color:#1f2937;margin:0;padding:24px;line-height:1.7}");
			sb.AppendLine(".wrap{max-width:900px;margin:0 auto}");
			sb.AppendLine("h1{font-size:22px;color:#111827;border-bottom:2px solid #e5e7eb;padding-bottom:10px}");
			sb.AppendLine(".meta{font-size:12px;color:#6b7280;margin-bottom:20px}");
			sb.AppendLine(".card{background:#fff;border:1px solid #e5e7eb;border-radius:10px;padding:16px 20px;margin-bottom:16px;box-shadow:0 1px 2px rgba(0,0,0,.04)}");
			sb.AppendLine(".card.user{background:#eef4ff;border-color:#c7d8fa}");
			sb.AppendLine(".role{font-weight:700;font-size:13px;color:#2563eb;margin-bottom:8px}");
			sb.AppendLine(".card.assistant .role{color:#0f766e}");
			sb.AppendLine("pre{background:#1e222a;color:#e5e7eb;padding:14px 16px;border-radius:8px;overflow-x:auto;font-family:Consolas,'Courier New',monospace;font-size:13.5px;line-height:1.55}");
			sb.AppendLine("code{background:#eef1f6;color:#b91c1c;padding:2px 5px;border-radius:4px;font-family:Consolas,monospace;font-size:90%}");
			sb.AppendLine("pre code{background:transparent;color:inherit;padding:0}");
			sb.AppendLine("p{margin:6px 0;white-space:pre-wrap;word-break:break-word}");
			sb.AppendLine("@media print{body{background:#fff;padding:0}.card{box-shadow:none;break-inside:avoid}}");
			sb.AppendLine("</style></head><body><div class=\"wrap\">");
			sb.Append("<h1>").Append(HtmlEsc(title)).AppendLine("</h1>");
			sb.Append("<div class=\"meta\">由 AiDesk 离线 AI 助手导出 · ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm")).AppendLine("</div>");
			if (conv != null && conv.Messages != null)
			{
				foreach (StoredMessage msg in conv.Messages)
				{
					bool isAsst = string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase);
					sb.Append("<div class=\"card ").Append(isAsst ? "assistant" : "user").AppendLine("\">");
					sb.Append("<div class=\"role\">").Append(isAsst ? "助手回答" : "我的提问").AppendLine("</div>");
					AppendMarkdownAsHtml(sb, msg.Content ?? "");
					sb.AppendLine("</div>");
				}
			}
			sb.AppendLine("</div></body></html>");
			return sb.ToString();
		}

		private static void AppendMarkdownAsHtml(StringBuilder sb, string text)
		{
			string[] lines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			bool inCode = false;
			StringBuilder para = new StringBuilder();
			Action flushPara = delegate
			{
				if (para.Length > 0)
				{
					sb.Append("<p>").Append(HtmlEsc(para.ToString().TrimEnd())).AppendLine("</p>");
					para.Length = 0;
				}
			};
			foreach (string line in lines)
			{
				string trimmed = line.TrimStart();
				if (trimmed.StartsWith("```", StringComparison.Ordinal))
				{
					if (!inCode)
					{
						flushPara();
						inCode = true;
						sb.Append("<pre><code>");
					}
					else
					{
						inCode = false;
						sb.AppendLine("</code></pre>");
					}
					continue;
				}
				if (inCode)
				{
					sb.AppendLine(HtmlEsc(line));
				}
				else
				{
					para.AppendLine(line);
				}
			}
			if (inCode) sb.AppendLine("</code></pre>");
			flushPara();
		}

		private static string HtmlEsc(string s)
		{
			if (string.IsNullOrEmpty(s)) return "";
			return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
		}
	}
}
