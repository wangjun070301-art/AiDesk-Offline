using System;
using System.Collections.Generic;

namespace AiDesk
{
	internal sealed class StoredConversation
	{
		public string Id { get; set; }

		public string Title { get; set; }

		public string UpdatedAt { get; set; }

		public string Mode { get; set; }

		public List<StoredMessage> Messages { get; set; }

		public StoredConversation()
		{
			Id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
			Title = "新对话";
			UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
			Mode = "code";
			Messages = new List<StoredMessage>();
		}

		public override string ToString()
		{
			string t = string.IsNullOrWhiteSpace(Title) ? "新对话" : Title.Trim();
			if (t.Length > 24)
			{
				t = t.Substring(0, 24) + "...";
			}
			return t;
		}
	}
}
