using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace AiDesk
{
	internal sealed class HistorySearchDialog : Form
	{
		private readonly string root;
		private readonly TextBox queryBox;
		private readonly ListBox resultList;
		private readonly RichTextBox previewBox;
		private readonly Label infoLabel;
		private List<ConversationSearchHit> currentHits = new List<ConversationSearchHit>();

		public string SelectedSessionId { get; private set; }

		public HistorySearchDialog(string appRoot)
		{
			root = appRoot;
			Text = "历史对话全文搜索（支持秒搜全部会话并跳转）";
			StartPosition = FormStartPosition.CenterParent;
			MinimumSize = new Size(680, 460);
			ClientSize = new Size(760, 500);
			Font = new Font("Microsoft YaHei UI", 9f);
			BackColor = Color.FromArgb(248, 249, 251);

			Panel topBar = new Panel
			{
				Dock = DockStyle.Top,
				Height = 44,
				Padding = new Padding(12, 6, 12, 6)
			};
			queryBox = new TextBox
			{
				Dock = DockStyle.Fill,
				Font = new Font("Microsoft YaHei UI", 9.5f)
			};
			Button searchBtn = new Button
			{
				Text = "搜索",
				Dock = DockStyle.Right,
				Width = 84,
				FlatStyle = FlatStyle.Flat,
				BackColor = Color.FromArgb(36, 99, 235),
				ForeColor = Color.White
			};
			searchBtn.FlatAppearance.BorderSize = 0;
			searchBtn.Click += delegate { RunSearch(); };
			queryBox.KeyDown += delegate(object s, KeyEventArgs e)
			{
				if (e.KeyCode == Keys.Enter)
				{
					e.SuppressKeyPress = true;
					RunSearch();
				}
			};
			topBar.Controls.Add(queryBox);
			topBar.Controls.Add(searchBtn);

			infoLabel = new Label
			{
				Dock = DockStyle.Top,
				Height = 26,
				Padding = new Padding(12, 0, 12, 0),
				TextAlign = ContentAlignment.MiddleLeft,
				ForeColor = Color.FromArgb(90, 98, 112),
				Text = "输入关键词（如“委托”“asyncio”“HashMap”）后回车，即可跨全部历史会话瞬间定位。"
			};

			SplitContainer split = new SplitContainer
			{
				Dock = DockStyle.Fill,
				SplitterDistance = 290,
				BackColor = Color.FromArgb(228, 232, 238)
			};
			resultList = new ListBox
			{
				Dock = DockStyle.Fill,
				BorderStyle = BorderStyle.None,
				IntegralHeight = false
			};
			resultList.SelectedIndexChanged += delegate { ShowSelectedPreview(); };
			resultList.DoubleClick += delegate { ConfirmSelection(); };
			split.Panel1.Padding = new Padding(12, 4, 4, 6);
			split.Panel1.Controls.Add(resultList);

			previewBox = new RichTextBox
			{
				Dock = DockStyle.Fill,
				ReadOnly = true,
				BorderStyle = BorderStyle.None,
				BackColor = Color.White,
				Font = new Font("Microsoft YaHei UI", 9f)
			};
			split.Panel2.Padding = new Padding(4, 4, 12, 6);
			split.Panel2.Controls.Add(previewBox);

			Panel bottomBar = new Panel
			{
				Dock = DockStyle.Bottom,
				Height = 46,
				Padding = new Padding(12, 8, 12, 8)
			};
			Button jumpBtn = new Button
			{
				Text = "跳转到该对话",
				Dock = DockStyle.Left,
				Width = 120,
				FlatStyle = FlatStyle.Flat,
				BackColor = Color.FromArgb(36, 99, 235),
				ForeColor = Color.White
			};
			jumpBtn.FlatAppearance.BorderSize = 0;
			jumpBtn.Click += delegate { ConfirmSelection(); };

			Button closeBtn = new Button
			{
				Text = "关闭",
				Dock = DockStyle.Right,
				Width = 84,
				FlatStyle = FlatStyle.Flat,
				BackColor = Color.White
			};
			closeBtn.Click += delegate { Close(); };

			bottomBar.Controls.Add(jumpBtn);
			bottomBar.Controls.Add(closeBtn);

			Controls.Add(split);
			Controls.Add(infoLabel);
			Controls.Add(topBar);
			Controls.Add(bottomBar);

			Shown += delegate { queryBox.Focus(); RunSearch(); };
		}

		private void RunSearch()
		{
			string kw = (queryBox.Text ?? "").Trim();
			currentHits = ConversationStore.SearchSessions(root, kw);
			resultList.Items.Clear();
			foreach (ConversationSearchHit h in currentHits)
			{
				string role = (h.Role == "assistant") ? "助手" : "你";
				resultList.Items.Add(string.Format("[{0}] {1} · {2}", role, h.SessionTitle, h.Snippet));
			}
			infoLabel.Text = string.IsNullOrEmpty(kw)
				? string.Format("共 {0} 条最近会话记录（双击或点左下角可跳转）", currentHits.Count)
				: string.Format("关键词“{0}”命中 {1} 条历史消息（双击可立即跳转）", kw, currentHits.Count);
			if (currentHits.Count > 0)
			{
				resultList.SelectedIndex = 0;
			}
			else
			{
				previewBox.Text = "未找到包含该关键词的历史对话。";
			}
		}

		private void ShowSelectedPreview()
		{
			int idx = resultList.SelectedIndex;
			if (idx < 0 || idx >= currentHits.Count) return;
			ConversationSearchHit h = currentHits[idx];
			previewBox.Text = string.Format("会话：{0}\r\n时间：{1}\r\n角色：{2}\r\n{3}\r\n\r\n{4}",
				h.SessionTitle,
				h.UpdatedAt ?? "",
				(h.Role == "assistant") ? "助手" : "你",
				new string('-', 52),
				h.FullContent ?? "");
		}

		private void ConfirmSelection()
		{
			int idx = resultList.SelectedIndex;
			if (idx < 0 || idx >= currentHits.Count) return;
			SelectedSessionId = currentHits[idx].SessionId;
			DialogResult = DialogResult.OK;
			Close();
		}
	}
}
