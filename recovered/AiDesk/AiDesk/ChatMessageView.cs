using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace AiDesk
{
	internal sealed class ChatMessageView : Panel
	{
		internal enum SpanKind
		{
			Heading1,
			Heading2,
			Heading3,
			Bold,
			InlineCode
		}

		internal struct FormatSpan
		{
			public int Start;
			public int Length;
			public SpanKind Kind;
		}

		private readonly bool assistant;

		private readonly Panel headerBar;

		private readonly FlowLayoutPanel stack;

		private readonly Label roleLabel;

		private readonly Button copyAllButton;

		private readonly Label statusLabel;

		private readonly Color bubbleColor;

		private string rawContent;

		private int contentWidth;

		private float baseFontSize = 9.5f;

		private RichTextBox streamingBox;

		private Font bodyFont;

		private Font boldFont;

		private Font h1Font;

		private Font h2Font;

		private Font h3Font;

		private Font codeFont;

		private Font inlineCodeFont;

		private static readonly Color TextColor = Color.FromArgb(35, 39, 45);

		private static readonly Color HeadingColor = Color.FromArgb(20, 32, 56);

		private static readonly Color MutedColor = Color.FromArgb(100, 107, 118);

		private static readonly Color BorderColor = Color.FromArgb(222, 226, 232);

		private static readonly Color CodeBackground = Color.FromArgb(35, 39, 45);

		private static readonly Color CodeText = Color.FromArgb(232, 236, 241);

		private static readonly Color InlineCodeBg = Color.FromArgb(231, 235, 242);

		private static readonly Color InlineCodeFg = Color.FromArgb(172, 42, 74);

		private static readonly Font RoleFont = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);

		private static readonly Font SmallUiFont = new Font("Microsoft YaHei UI", 8f);

		private string lastStreamText = "";

		public bool Assistant
		{
			get
			{
				return assistant;
			}
		}

		public string RawContent
		{
			get
			{
				return rawContent;
			}
		}

		public event Action<string> CopySucceeded;

		public ChatMessageView(bool assistant, string content, int width)
			: this(assistant, content, width, 9.5f)
		{
		}

		public ChatMessageView(bool assistant, string content, int width, float fontSize)
		{
			this.assistant = assistant;
			rawContent = content ?? "";
			baseFontSize = Math.Max(8f, Math.Min(16f, fontSize));
			RebuildFonts();
			bubbleColor = (assistant ? Color.FromArgb(245, 246, 248) : Color.FromArgb(225, 235, 252));
			base.Width = width;
			AutoSize = false;
			BackColor = bubbleColor;
			base.Padding = new Padding(12, 6, 12, 8);
			base.Margin = new Padding(0, 0, 0, 6);
			contentWidth = Math.Max(120, width - 24);

			Size copySz = TextRenderer.MeasureText("复制全文", SmallUiFont);
			int copyW = Math.Max(82, copySz.Width + 24);
			int copyH = Math.Max(26, copySz.Height + 10);
			int headerH = Math.Max(30, copyH + 4);

			headerBar = new Panel
			{
				Dock = DockStyle.Top,
				Height = headerH,
				BackColor = Color.Transparent,
				Padding = new Padding(0, 0, 0, 4)
			};

			roleLabel = new Label
			{
				Text = (assistant ? "助手" : "你"),
				AutoSize = true,
				Dock = DockStyle.Left,
				TextAlign = ContentAlignment.MiddleLeft,
				Font = RoleFont,
				ForeColor = (assistant ? Color.FromArgb(36, 88, 193) : Color.FromArgb(48, 86, 147)),
				BackColor = Color.Transparent
			};
			copyAllButton = new Button
			{
				Text = "复制全文",
				Dock = DockStyle.Right,
				Width = copyW,
				FlatStyle = FlatStyle.Flat,
				BackColor = Color.FromArgb(244, 246, 249),
				ForeColor = TextColor,
				Font = SmallUiFont,
				Visible = assistant,
				TabStop = true
			};
			copyAllButton.FlatAppearance.BorderColor = BorderColor;
			copyAllButton.Click += delegate
			{
				if (CopyText(rawContent ?? "", "已复制完整回答"))
				{
					ShowCopyFeedback(copyAllButton, "已复制完整回答");
				}
			};
			statusLabel = new Label
			{
				Text = "",
				AutoSize = true,
				Dock = DockStyle.Right,
				TextAlign = ContentAlignment.MiddleRight,
				Padding = new Padding(0, 0, 8, 0),
				Font = SmallUiFont,
				ForeColor = MutedColor,
				BackColor = Color.Transparent,
				Visible = false
			};
			headerBar.Controls.Add(roleLabel);
			headerBar.Controls.Add(statusLabel);
			headerBar.Controls.Add(copyAllButton);

			stack = new FlowLayoutPanel
			{
				AutoSize = false,
				FlowDirection = FlowDirection.TopDown,
				WrapContents = false,
				BackColor = bubbleColor,
				Location = new Point(12, base.Padding.Top + headerH + 2),
				Width = contentWidth,
				Height = 1,
				TabStop = false
			};
			base.Controls.Add(stack);
			base.Controls.Add(headerBar);
			base.Paint += OnPaintBubble;
			Render();
		}

		private void RebuildFonts()
		{
			DisposeFonts();
			bodyFont = new Font("Microsoft YaHei UI", baseFontSize);
			boldFont = new Font("Microsoft YaHei UI", baseFontSize, FontStyle.Bold);
			h1Font = new Font("Microsoft YaHei UI", baseFontSize + 3f, FontStyle.Bold);
			h2Font = new Font("Microsoft YaHei UI", baseFontSize + 2f, FontStyle.Bold);
			h3Font = new Font("Microsoft YaHei UI", baseFontSize + 1f, FontStyle.Bold);
			codeFont = new Font("Consolas", baseFontSize);
			inlineCodeFont = new Font("Consolas", Math.Max(8f, baseFontSize - 0.5f));
		}

		private void DisposeFonts()
		{
			if (bodyFont != null) { bodyFont.Dispose(); bodyFont = null; }
			if (boldFont != null) { boldFont.Dispose(); boldFont = null; }
			if (h1Font != null) { h1Font.Dispose(); h1Font = null; }
			if (h2Font != null) { h2Font.Dispose(); h2Font = null; }
			if (h3Font != null) { h3Font.Dispose(); h3Font = null; }
			if (codeFont != null) { codeFont.Dispose(); codeFont = null; }
			if (inlineCodeFont != null) { inlineCodeFont.Dispose(); inlineCodeFont = null; }
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				DisposeFonts();
			}
			base.Dispose(disposing);
		}

		public void SetFontSize(float fontSize)
		{
			float clamped = Math.Max(8f, Math.Min(16f, fontSize));
			if (Math.Abs(clamped - baseFontSize) > 0.05f)
			{
				baseFontSize = clamped;
				RebuildFonts();
				if (streamingBox == null)
				{
					Render();
				}
				else
				{
					streamingBox.Font = bodyFont;
					int h = MeasureTextHeight(streamingBox.Text, stack.Width - 8, bodyFont);
					streamingBox.Height = h;
					stack.Height = h;
					base.Height = stack.Bottom + base.Padding.Bottom;
				}
			}
		}

		public void SetWidth(int width)
		{
			int safeW = Math.Max(180, width);
			int targetContentW = Math.Max(120, safeW - 24);
			if (safeW != base.Width || targetContentW != contentWidth || stack.Width != targetContentW)
			{
				base.Width = safeW;
				contentWidth = targetContentW;
				stack.Location = new Point(12, base.Padding.Top + headerBar.Height + 2);
				stack.Width = contentWidth;
				Render();
			}
		}

		public void SetContent(string content)
		{
			rawContent = content ?? "";
			Render();
		}

		/// <summary>
		/// 净化流式/最终显示文本：折叠原始动作 JSON 标签，并将 RichTextBox 不支持的彩色 Emoji 映射为清晰标识，彻底消除 □ 豆腐块乱码。
		/// </summary>
		internal static string SanitizeDisplayText(string text, bool isStreaming)
		{
			if (string.IsNullOrEmpty(text))
			{
				return "";
			}
			string s = text;
			if (isStreaming)
			{
				int tagIdx = FindFirstActionTagIndex(s);
				if (tagIdx >= 0)
				{
					s = s.Substring(0, tagIdx).TrimEnd() + "\r\n\r\n[正在整理本地操作，请稍候...]";
				}
			}
			// 常见彩色 Emoji 优雅降级为中文标识
			s = s.Replace("💡", "[提示]")
				.Replace("✅", "[完成]")
				.Replace("⚠\uFE0F", "[注意]")
				.Replace("⚠", "[注意]")
				.Replace("❌", "[失败]")
				.Replace("🚀", "[加速]")
				.Replace("🛠\uFE0F", "[修复]")
				.Replace("🛠", "[修复]")
				.Replace("🔄", "[重试]")
				.Replace("🔧", "[工具]")
				.Replace("📌", "[要点]")
				.Replace("📎", "[附件]")
				.Replace("⚡", "[极速]")
				.Replace("🎯", "[目标]")
				.Replace("📄", "[文档]")
				.Replace("📝", "[笔记]")
				.Replace("📊", "[图表]")
				.Replace("🎉", "[完成]")
				.Replace("🔍", "[检索]")
				.Replace("📦", "[打包]");

			// 过滤其余 UTF-16 高位代理 Emoji 与变体选择符，防止 Microsoft YaHei UI 渲染出 □ 豆腐块
			StringBuilder sb = new StringBuilder(s.Length);
			for (int i = 0; i < s.Length; i++)
			{
				char ch = s[i];
				if (ch == '\uFE0F' || ch == '\uFE0E' || ch == '\u200D')
				{
					continue;
				}
				if (char.IsHighSurrogate(ch))
				{
					if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
					{
						i++;
					}
					continue;
				}
				if (char.IsLowSurrogate(ch))
				{
					continue;
				}
				sb.Append(ch);
			}
			return sb.ToString();
		}

		private static int FindFirstActionTagIndex(string s)
		{
			int best = -1;
			string[] tags = new string[] { "<code_action>", "<office_action>", "<tool_call>" };
			for (int i = 0; i < tags.Length; i++)
			{
				int idx = s.IndexOf(tags[i], StringComparison.OrdinalIgnoreCase);
				if (idx >= 0 && (best < 0 || idx < best))
				{
					best = idx;
				}
			}
			return best;
		}

		public void SetStreamingText(string content)
		{
			rawContent = content ?? "";
			string clean = SanitizeDisplayText(rawContent, true);
			string text = (string.IsNullOrWhiteSpace(clean) ? "正在生成..." : clean);
			if (streamingBox == null)
			{
				stack.SuspendLayout();
				DisposeChildren(stack);
				streamingBox = CreateSelectableText(text, bubbleColor);
				streamingBox.SetBounds(0, 0, stack.Width, 24);
				stack.Controls.Add(streamingBox);
				stack.ResumeLayout();
				lastStreamText = text;
			}
			else if (!string.Equals(lastStreamText, text, StringComparison.Ordinal))
			{
				if (text.Length > lastStreamText.Length && text.StartsWith(lastStreamText, StringComparison.Ordinal))
				{
					string delta = text.Substring(lastStreamText.Length);
					streamingBox.SelectionStart = streamingBox.TextLength;
					streamingBox.SelectionLength = 0;
					streamingBox.AppendText(delta);
				}
				else
				{
					streamingBox.Text = text;
				}
				lastStreamText = text;
			}
			else
			{
				return;
			}
			int num = MeasureTextHeight(text, stack.Width - 8, streamingBox.Font);
			if (streamingBox.Height != num)
			{
				streamingBox.Height = num;
				stack.Height = num;
				base.Height = stack.Bottom + base.Padding.Bottom;
			}
		}

		public void SetStatus(string text)
		{
			statusLabel.Text = text ?? "";
			statusLabel.Visible = !string.IsNullOrWhiteSpace(statusLabel.Text);
			copyAllButton.Visible = assistant && string.IsNullOrWhiteSpace(statusLabel.Text);
		}

		private void UpdateStackLayout()
		{
			int num = 0;
			foreach (Control control in stack.Controls)
			{
				control.Location = new Point(0, num);
				num += control.Height + 4;
			}
			stack.Height = Math.Max(1, num);
			base.Height = stack.Bottom + base.Padding.Bottom;
		}

		private void Render()
		{
			streamingBox = null;
			stack.SuspendLayout();
			DisposeChildren(stack);
			stack.Controls.Clear();
			List<ContentSegment> list = ParseSegments(SanitizeDisplayText(rawContent, false));
			int num = 0;
			foreach (ContentSegment item in list)
			{
				Control control;
				if (item.IsCode)
				{
					control = CreateCodeBlock(item, stack.Width);
				}
				else
				{
					string value = item.Text.Trim('\r', '\n');
					if (string.IsNullOrWhiteSpace(value))
					{
						continue;
					}
					List<FormatSpan> spans = null;
					string displayText = assistant ? ParseInlineMarkdown(value, out spans) : value;
					RichTextBox richTextBox = CreateSelectableText(displayText, bubbleColor);
					if (assistant && spans != null && spans.Count > 0)
					{
						ApplyMarkdownFormatting(richTextBox, spans);
					}
					int num2 = MeasureTextHeight(displayText, stack.Width - 8, (assistant && spans != null && spans.Count > 0) ? boldFont : richTextBox.Font);
					if (assistant && spans != null && spans.Count > 0)
					{
						num2 += 16;
					}
					richTextBox.SetBounds(0, 0, stack.Width, num2);
					Action<RichTextBox> syncHeight = delegate(RichTextBox box)
					{
						if (box != null && !box.IsDisposed && box.IsHandleCreated && box.TextLength > 0)
						{
							Point firstPt = box.GetPositionFromCharIndex(0);
							Point lastPt = box.GetPositionFromCharIndex(box.TextLength);
							int spanHeight = Math.Max(0, lastPt.Y - firstPt.Y);
							int need = spanHeight + (int)(box.Font.Height * 1.8) + 16;
							if (need > box.Height)
							{
								box.Height = need;
								UpdateStackLayout();
							}
						}
					};
					richTextBox.ContentsResized += delegate(object s, ContentsResizedEventArgs e)
					{
						RichTextBox box = s as RichTextBox;
						if (box != null && !box.IsDisposed)
						{
							int pad = Math.Max(20, box.Font.Height);
							int exactHeight = Math.Max(box.Font.Height + pad, e.NewRectangle.Height + pad);
							if (box.TextLength > 0 && box.IsHandleCreated)
							{
								Point firstPt = box.GetPositionFromCharIndex(0);
								Point lastPt = box.GetPositionFromCharIndex(box.TextLength);
								int spanHeight = Math.Max(0, lastPt.Y - firstPt.Y) + (int)(box.Font.Height * 1.8) + 16;
								exactHeight = Math.Max(exactHeight, spanHeight);
							}
							if (Math.Abs(box.Height - exactHeight) > 1)
							{
								box.Height = exactHeight;
								UpdateStackLayout();
							}
						}
					};
					richTextBox.HandleCreated += delegate(object s, EventArgs e)
					{
						RichTextBox box = s as RichTextBox;
						if (box != null && !box.IsDisposed)
						{
							box.BeginInvoke(new Action(delegate { syncHeight(box); }));
						}
					};
					richTextBox.SizeChanged += delegate(object s, EventArgs e)
					{
						syncHeight(s as RichTextBox);
					};
					control = richTextBox;
				}
				control.Location = new Point(0, num);
				control.Margin = new Padding(0, 0, 0, 4);
				stack.Controls.Add(control);
				num += control.Height + 4;
			}
			stack.Height = Math.Max(1, num);
			stack.ResumeLayout();
			base.Height = stack.Bottom + base.Padding.Bottom;
		}

		private void ApplyMarkdownFormatting(RichTextBox rtb, List<FormatSpan> spans)
		{
			int textLen = rtb.TextLength;
			foreach (FormatSpan span in spans)
			{
				if (span.Start < 0 || span.Length <= 0 || span.Start + span.Length > textLen)
				{
					continue;
				}
				rtb.Select(span.Start, span.Length);
				switch (span.Kind)
				{
				case SpanKind.Heading1:
					rtb.SelectionFont = h1Font;
					rtb.SelectionColor = HeadingColor;
					break;
				case SpanKind.Heading2:
					rtb.SelectionFont = h2Font;
					rtb.SelectionColor = HeadingColor;
					break;
				case SpanKind.Heading3:
					rtb.SelectionFont = h3Font;
					rtb.SelectionColor = HeadingColor;
					break;
				case SpanKind.Bold:
					rtb.SelectionFont = boldFont;
					break;
				case SpanKind.InlineCode:
					rtb.SelectionFont = inlineCodeFont;
					rtb.SelectionColor = InlineCodeFg;
					rtb.SelectionBackColor = InlineCodeBg;
					break;
				}
			}
			rtb.Select(0, 0);
		}

		internal static string ParseInlineMarkdown(string markdown, out List<FormatSpan> spans)
		{
			spans = new List<FormatSpan>();
			string[] lines = (markdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			StringBuilder sb = new StringBuilder();
			for (int li = 0; li < lines.Length; li++)
			{
				string line = lines[li];
				if (li > 0)
				{
					sb.Append('\n');
				}
				string trimmed = line.TrimStart();
				if (trimmed == "---" || trimmed == "***" || trimmed == "___")
				{
					sb.Append("────────────────────");
					continue;
				}
				SpanKind? headingKind = null;
				if (trimmed.StartsWith("### ", StringComparison.Ordinal) || trimmed.StartsWith("#### ", StringComparison.Ordinal))
				{
					headingKind = SpanKind.Heading3;
					line = trimmed.Substring(trimmed.IndexOf(' ') + 1);
				}
				else if (trimmed.StartsWith("## ", StringComparison.Ordinal))
				{
					headingKind = SpanKind.Heading2;
					line = trimmed.Substring(3);
				}
				else if (trimmed.StartsWith("# ", StringComparison.Ordinal))
				{
					headingKind = SpanKind.Heading1;
					line = trimmed.Substring(2);
				}

				int lineStart = sb.Length;
				AppendFormattedLine(line, sb, spans);
				int lineLen = sb.Length - lineStart;
				if (headingKind.HasValue && lineLen > 0)
				{
					spans.Add(new FormatSpan { Start = lineStart, Length = lineLen, Kind = headingKind.Value });
				}
			}
			return sb.ToString();
		}

		private static void AppendFormattedLine(string line, StringBuilder sb, List<FormatSpan> spans)
		{
			int i = 0;
			int len = line.Length;
			while (i < len)
			{
				if (line[i] == '`')
				{
					int close = line.IndexOf('`', i + 1);
					if (close > i + 1)
					{
						int start = sb.Length;
						string inner = line.Substring(i + 1, close - i - 1);
						sb.Append(inner);
						spans.Add(new FormatSpan { Start = start, Length = inner.Length, Kind = SpanKind.InlineCode });
						i = close + 1;
						continue;
					}
				}
				if (i + 1 < len && line[i] == '*' && line[i + 1] == '*')
				{
					int close = line.IndexOf("**", i + 2, StringComparison.Ordinal);
					if (close > i + 2)
					{
						int start = sb.Length;
						string inner = line.Substring(i + 2, close - i - 2);
						sb.Append(inner);
						spans.Add(new FormatSpan { Start = start, Length = inner.Length, Kind = SpanKind.Bold });
						i = close + 2;
						continue;
					}
				}
				sb.Append(line[i]);
				i++;
			}
		}

		private RichTextBox CreateSelectableText(string text, Color background)
		{
			return new RichTextBox
			{
				Text = text,
				ReadOnly = true,
				BorderStyle = BorderStyle.None,
				ScrollBars = RichTextBoxScrollBars.None,
				WordWrap = true,
				DetectUrls = false,
				HideSelection = false,
				ShortcutsEnabled = true,
				BackColor = background,
				ForeColor = TextColor,
				Font = bodyFont,
				Cursor = Cursors.IBeam,
				TabStop = true,
				ContextMenuStrip = CreateCopyMenu()
			};
		}

		private Panel CreateCodeBlock(ContentSegment segment, int width)
		{
			string code = segment.Text ?? "";
			Font font = codeFont;
			int num = MeasureCodeHeight(code, font, 640);
			Size btnSz = TextRenderer.MeasureText("复制代码", SmallUiFont);
			int btnW = Math.Max(82, btnSz.Width + 24);
			int btnH = Math.Max(26, btnSz.Height + 10);
			int num2 = Math.Max(34, btnH + 8);
			Panel obj = new Panel
			{
				Width = width,
				Height = num2 + num,
				BackColor = Color.FromArgb(239, 241, 245),
				Padding = new Padding(0)
			};
			Panel panel = new Panel
			{
				Dock = DockStyle.Top,
				Height = num2,
				BackColor = Color.FromArgb(239, 241, 245),
				Padding = new Padding(10, 4, 8, 4)
			};
			string langText = string.IsNullOrWhiteSpace(segment.Language) ? "代码" : segment.Language;
			Label value = new Label
			{
				Text = langText,
				AutoSize = true,
				Dock = DockStyle.Left,
				TextAlign = ContentAlignment.MiddleLeft,
				Font = SmallUiFont,
				ForeColor = MutedColor,
				BackColor = Color.Transparent
			};
			Button copy = new Button
			{
				Text = "复制代码",
				Dock = DockStyle.Right,
				Width = btnW,
				FlatStyle = FlatStyle.Flat,
				BackColor = Color.FromArgb(247, 248, 250),
				ForeColor = TextColor,
				Font = SmallUiFont
			};
			copy.FlatAppearance.BorderColor = BorderColor;
			copy.Click += delegate
			{
				if (CopyText(code, "代码已复制"))
				{
					ShowCopyFeedback(copy, "代码已复制");
				}
			};
			RichTextBox value2 = new RichTextBox
			{
				Text = code,
				Dock = DockStyle.Fill,
				ReadOnly = true,
				BorderStyle = BorderStyle.None,
				ScrollBars = RichTextBoxScrollBars.Both,
				WordWrap = false,
				DetectUrls = false,
				HideSelection = false,
				ShortcutsEnabled = true,
				BackColor = CodeBackground,
				ForeColor = CodeText,
				Font = font,
				Cursor = Cursors.IBeam,
				TabStop = true,
				ContextMenuStrip = CreateCopyMenu()
			};
			panel.Controls.Add(value);
			panel.Controls.Add(copy);
			obj.Controls.Add(value2);
			obj.Controls.Add(panel);
			return obj;
		}

		private static int MeasureTextHeight(string text, int width, Font font)
		{
			int num = TextRenderer.MeasureText((text.Length == 0) ? " " : text, font, new Size(Math.Max(40, width - 8), int.MaxValue), TextFormatFlags.TextBoxControl | TextFormatFlags.WordBreak).Height;
			int lines = 1;
			for (int i = 0; i < text.Length; i++)
			{
				if (text[i] == '\n') lines++;
			}
			return Math.Max(font.Height + 12, num + lines * 6 + 24);
		}

		private static int MeasureCodeHeight(string text, Font font, int maxHeight)
		{
			string[] array = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			int val = Math.Max(1, array.Length) * (font.Height + 3) + 12;
			return Math.Min(maxHeight, Math.Max(34, val));
		}

		private static ContextMenuStrip CreateCopyMenu()
		{
			ContextMenuStrip menu = new ContextMenuStrip();
			menu.Items.Add("复制选中", null, delegate
			{
				RichTextBox richTextBox = menu.SourceControl as RichTextBox;
				if (richTextBox != null && richTextBox.SelectionLength > 0)
				{
					CopyText(richTextBox.SelectedText, "已复制选中文本");
				}
			});
			menu.Items.Add("全选", null, delegate
			{
				RichTextBox richTextBox = menu.SourceControl as RichTextBox;
				if (richTextBox != null)
				{
					richTextBox.SelectAll();
					richTextBox.Focus();
				}
			});
			return menu;
		}

		public void ShowCopyFeedback(Control anchor, string text)
		{
			Action<string> action = this.CopySucceeded;
			if (action != null)
			{
				action(text);
			}
		}

		private static bool CopyText(string text, string successMessage)
		{
			if (string.IsNullOrEmpty(text))
			{
				return false;
			}
			for (int i = 0; i < 4; i++)
			{
				try
				{
					Clipboard.SetText(text);
					return true;
				}
				catch
				{
					Thread.Sleep(80);
				}
			}
			MessageBox.Show("剪贴板正被其他程序占用，请稍后重试。", "离线 AI 助手", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
			return false;
		}

		internal static string CodeToCopy(string rawContent)
		{
			List<ContentSegment> list = ParseSegments(rawContent);
			string obj;
			if (!list.Exists((ContentSegment s) => s.IsCode))
			{
				obj = rawContent;
				if (obj == null)
				{
					return "";
				}
			}
			else
			{
				obj = string.Join("\r\n\r\n", from s in list
					where s.IsCode
					select s.Text);
			}
			return obj;
		}

		private void OnPaintBubble(object sender, PaintEventArgs e)
		{
			if (assistant)
			{
				return;
			}
			using (GraphicsPath path = RoundedRect(new Rectangle(0, 0, base.Width - 1, base.Height - 1), 10))
			{
				using (Pen pen = new Pen(assistant ? BorderColor : Color.FromArgb(205, 219, 244)))
				{
					e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
					e.Graphics.DrawPath(pen, path);
				}
			}
		}

		private static GraphicsPath RoundedRect(Rectangle rect, int radius)
		{
			GraphicsPath graphicsPath = new GraphicsPath();
			int num = radius * 2;
			graphicsPath.AddArc(rect.X, rect.Y, num, num, 180f, 90f);
			graphicsPath.AddArc(rect.Right - num, rect.Y, num, num, 270f, 90f);
			graphicsPath.AddArc(rect.Right - num, rect.Bottom - num, num, num, 0f, 90f);
			graphicsPath.AddArc(rect.X, rect.Bottom - num, num, num, 90f, 90f);
			graphicsPath.CloseFigure();
			return graphicsPath;
		}

		private static void DisposeChildren(Control parent)
		{
			for (int i = parent.Controls.Count - 1; i >= 0; i--)
			{
				Control control = parent.Controls[i];
				parent.Controls.RemoveAt(i);
				control.Dispose();
			}
		}

		internal static List<ContentSegment> ParseSegments(string content)
		{
			List<ContentSegment> list = new List<ContentSegment>();
			string[] array = (content ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			StringBuilder stringBuilder = new StringBuilder();
			StringBuilder stringBuilder2 = new StringBuilder();
			string language = "";
			bool flag = false;
			string[] array2 = array;
			foreach (string text in array2)
			{
				string text2 = text.Trim();
				if (text2.StartsWith("```", StringComparison.Ordinal))
				{
					if (!flag)
					{
						if (stringBuilder.Length > 0)
						{
							list.Add(new ContentSegment
							{
								IsCode = false,
								Text = stringBuilder.ToString()
							});
							stringBuilder.Clear();
						}
						flag = true;
						language = text2.Substring(3).Trim();
					}
					else
					{
						list.Add(new ContentSegment
						{
							IsCode = true,
							Language = language,
							Text = stringBuilder2.ToString().TrimEnd('\n')
						});
						stringBuilder2.Clear();
						flag = false;
						language = "";
					}
				}
				else if (flag)
				{
					stringBuilder2.Append(text).Append('\n');
				}
				else
				{
					stringBuilder.Append(text).Append('\n');
				}
			}
			if (flag)
			{
				list.Add(new ContentSegment
				{
					IsCode = true,
					Language = language,
					Text = stringBuilder2.ToString().TrimEnd('\n')
				});
			}
			else if (stringBuilder.Length > 0)
			{
				list.Add(new ContentSegment
				{
					IsCode = false,
					Text = stringBuilder.ToString()
				});
			}
			return list;
		}
	}
}
