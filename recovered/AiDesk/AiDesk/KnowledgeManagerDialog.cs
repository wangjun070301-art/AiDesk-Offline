using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace AiDesk
{
	internal sealed class KnowledgeManagerDialog : Form
	{
		private readonly KnowledgeBase kb;
		private readonly ListBox docList;
		private readonly TextBox searchInput;
		private readonly RichTextBox previewBox;
		private readonly Label summaryLabel;

		public KnowledgeManagerDialog(KnowledgeBase knowledgeBase)
		{
			kb = knowledgeBase;
			Text = "本地知识库管理（查看 / 检索测试 / 单篇删除）";
			StartPosition = FormStartPosition.CenterParent;
			MinimumSize = new Size(680, 480);
			ClientSize = new Size(760, 520);
			Font = new Font("Microsoft YaHei UI", 9f);
			BackColor = Color.FromArgb(248, 249, 251);

			summaryLabel = new Label
			{
				Dock = DockStyle.Top,
				Height = 30,
				TextAlign = ContentAlignment.MiddleLeft,
				Padding = new Padding(12, 0, 12, 0),
				ForeColor = Color.FromArgb(60, 68, 82)
			};

			Panel topBar = new Panel
			{
				Dock = DockStyle.Top,
				Height = 40,
				Padding = new Padding(12, 4, 12, 4)
			};
			searchInput = new TextBox
			{
				Dock = DockStyle.Fill,
				Font = new Font("Microsoft YaHei UI", 9.5f)
			};
			Button testBtn = new Button
			{
				Text = "测试召回",
				Dock = DockStyle.Right,
				Width = 90,
				FlatStyle = FlatStyle.Flat,
				BackColor = Color.FromArgb(36, 99, 235),
				ForeColor = Color.White
			};
			testBtn.FlatAppearance.BorderSize = 0;
			testBtn.Click += delegate { RunSearchTest(); };
			searchInput.KeyDown += delegate(object s, KeyEventArgs e)
			{
				if (e.KeyCode == Keys.Enter)
				{
					e.SuppressKeyPress = true;
					RunSearchTest();
				}
			};
			topBar.Controls.Add(searchInput);
			topBar.Controls.Add(testBtn);

			SplitContainer split = new SplitContainer
			{
				Dock = DockStyle.Fill,
				SplitterDistance = 270,
				BackColor = Color.FromArgb(228, 232, 238)
			};

			docList = new ListBox
			{
				Dock = DockStyle.Fill,
				BorderStyle = BorderStyle.None,
				IntegralHeight = false,
				Font = new Font("Microsoft YaHei UI", 9f)
			};
			split.Panel1.Padding = new Padding(12, 6, 4, 6);
			split.Panel1.Controls.Add(docList);

			previewBox = new RichTextBox
			{
				Dock = DockStyle.Fill,
				ReadOnly = true,
				BorderStyle = BorderStyle.None,
				BackColor = Color.White,
				Font = new Font("Microsoft YaHei UI", 9f),
				Text = "在上方输入任意编程问题（如“C# 卡死怎么办”或“Java 虚拟线程”），点击“测试召回”即可实时预览知识库命中的卡片。"
			};
			split.Panel2.Padding = new Padding(4, 6, 12, 6);
			split.Panel2.Controls.Add(previewBox);

			Panel bottomBar = new Panel
			{
				Dock = DockStyle.Bottom,
				Height = 46,
				Padding = new Padding(12, 8, 12, 8)
			};
			Button delBtn = new Button
			{
				Text = "删除选中文档",
				Dock = DockStyle.Left,
				Width = 115,
				FlatStyle = FlatStyle.Flat,
				BackColor = Color.FromArgb(254, 242, 242),
				ForeColor = Color.FromArgb(185, 28, 28)
			};
			delBtn.FlatAppearance.BorderColor = Color.FromArgb(245, 200, 200);
			delBtn.Click += delegate
			{
				string selected = SelectedSourceName();
				if (string.IsNullOrEmpty(selected))
				{
					MessageBox.Show(this, "请先在左侧列表选中一篇文档。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
					return;
				}
				if (kb.RemoveDocument(selected))
				{
					RefreshDocList();
					previewBox.Text = "已移除文档：" + selected;
				}
			};

			Button closeBtn = new Button
			{
				Text = "关闭",
				Dock = DockStyle.Right,
				Width = 84,
				FlatStyle = FlatStyle.Flat,
				BackColor = Color.White
			};
			closeBtn.Click += delegate { Close(); };

			bottomBar.Controls.Add(delBtn);
			bottomBar.Controls.Add(closeBtn);

			Controls.Add(split);
			Controls.Add(topBar);
			Controls.Add(summaryLabel);
			Controls.Add(bottomBar);

			RefreshDocList();
		}

		private string SelectedSourceName()
		{
			string item = docList.SelectedItem as string;
			if (string.IsNullOrEmpty(item)) return null;
			int idx = item.LastIndexOf(" (", StringComparison.Ordinal);
			return idx > 0 ? item.Substring(0, idx) : item;
		}

		private void RefreshDocList()
		{
			docList.Items.Clear();
			List<KeyValuePair<string, int>> stats = kb.ListDocumentStats();
			foreach (KeyValuePair<string, int> kv in stats)
			{
				docList.Items.Add(kv.Key + " (" + kv.Value + " 卡片)");
			}
			summaryLabel.Text = string.Format("当前已入库 {0} 篇知识文档，共 {1} 个语义知识卡片（支持同义词扩展与毫秒级混合 RAG 召回）", kb.DocumentCount, kb.ChunkCount);
		}

		private void RunSearchTest()
		{
			string q = (searchInput.Text ?? "").Trim();
			if (string.IsNullOrEmpty(q)) return;
			List<KbHit> hits = kb.Query(q, 4);
			if (hits.Count == 0)
			{
				previewBox.Text = "未命中高相关知识卡片（闲聊或低相关问题不会误注入知识库，避免浪费纯 CPU 算力）。";
				return;
			}
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("查询扩展后召回 Top-" + hits.Count + " 卡片：\r\n");
			for (int i = 0; i < hits.Count; i++)
			{
				sb.AppendLine(string.Format("【#{0} 来源：{1} · 片段{2} · 分数 {3:F4}】", i + 1, hits[i].Chunk.Source, hits[i].Chunk.ChunkIndex, hits[i].Score));
				sb.AppendLine(hits[i].Chunk.Text);
				sb.AppendLine(new string('-', 56));
			}
			previewBox.Text = sb.ToString();
		}
	}
}
