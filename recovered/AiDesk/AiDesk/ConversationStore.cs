using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace AiDesk
{
	internal static class ConversationStore
	{
		private const int MaxMessages = 60;

		private const int MaxCharacters = 40000;

		private const int MaxSessions = 30;

		public static StoredConversation Load(string root, string mode)
		{
			List<StoredConversation> sessions = ListSessions(root);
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
	}
}
