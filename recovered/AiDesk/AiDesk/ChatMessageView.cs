using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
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

		private sealed class TextBlockMeta
		{
			public string DisplayText;
			public bool HasHeading;
			public bool HasFormattedSpans;
			public int ReportedRectHeight;
		}

		private readonly bool assistant;

		private readonly Panel headerBar;

		// 使用普通 Panel 替代 FlowLayoutPanel，由 RelayoutBlocks 作为唯一布局真相源，彻底消除自动流排布与手动坐标冲突导致的上下重叠/裁切
		private readonly Panel stack;

		private readonly Label roleLabel;

		private readonly Button copyAllButton;

		private readonly Label statusLabel;

		private readonly Color bubbleColor;

		private string rawContent;

		private int contentWidth;

		private float baseFontSize = 9.5f;

		private RichTextBox streamingBox;

		private bool relayouting;

		private Font bodyFont;

		private Font boldFont;

		private Font h1Font;

		private Font h2Font;

		private Font h3Font;

		private Font codeFont;

		private Font inlineCodeFont;

		private const int BlockGap = 8;

		private static readonly Color TextColor = Color.FromArgb(26, 42, 42);

		private static readonly Color HeadingColor = Color.FromArgb(16, 50, 49);

		private static readonly Color MutedColor = Color.FromArgb(82, 101, 100);

		private static readonly Color BorderColor = Color.FromArgb(206, 218, 215);

		private static readonly Color CodeBackground = Color.FromArgb(26, 42, 42);

		private static readonly Color CodeText = Color.FromArgb(232, 236, 241);

		private static readonly Color InlineCodeBg = Color.FromArgb(232, 240, 238);

		private static readonly Color InlineCodeFg = Color.FromArgb(172, 42, 74);

		private static readonly Font RoleFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);

		private static readonly Font SmallUiFont = new Font("Microsoft YaHei UI", 8.5f);

		private string lastStreamText = "";

		private int streamCachedWidth = -1;

		private float streamCachedFontSize = -1f;

		private int streamingFullMeasureCount;

		internal int StreamingFullMeasureCount
		{
			get { return streamingFullMeasureCount; }
		}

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

		private const int WM_USER = 0x0400;
		private const int EM_FORMATRANGE = WM_USER + 57;

		[StructLayout(LayoutKind.Sequential)]
		private struct RECT
		{
			public int Left;
			public int Top;
			public int Right;
			public int Bottom;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct CHARRANGE
		{
			public int cpMin;
			public int cpMax;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct FORMATRANGE
		{
			public IntPtr hdc;
			public IntPtr hdcTarget;
			public RECT rc;
			public RECT rcPage;
			public CHARRANGE chrg;
		}

		[DllImport("user32.dll", CharSet = CharSet.Auto)]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref FORMATRANGE lParam);

		[DllImport("user32.dll", CharSet = CharSet.Auto)]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

		public event Action<string> CopySucceeded;

		public event Action<string, string> RunCodeRequested;

		public event EventHandler HeightChanged;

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
			bubbleColor = assistant ? Color.White : Color.FromArgb(235, 245, 241);
			base.Width = Math.Max(180, width);
			AutoSize = false;
			BackColor = bubbleColor;
			base.Padding = new Padding(12, 8, 12, 10);
			base.Margin = new Padding(0, 0, 0, 8);
			contentWidth = Math.Max(120, base.Width - 24);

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
				Text = assistant ? "AiDesk" : "你",
				AutoSize = true,
				Dock = DockStyle.Left,
				TextAlign = ContentAlignment.MiddleLeft,
				Font = RoleFont,
				ForeColor = assistant ? Color.FromArgb(0, 103, 93) : TextColor,
				BackColor = Color.Transparent
			};
			copyAllButton = new Button
			{
				Text = "复制全文",
				Dock = DockStyle.Right,
				Width = copyW,
				FlatStyle = FlatStyle.Flat,
				BackColor = bubbleColor,
				ForeColor = MutedColor,
				Cursor = Cursors.Hand,
				Font = SmallUiFont,
				Visible = assistant,
				TabStop = true
			};
			copyAllButton.FlatAppearance.BorderSize = 0;
			copyAllButton.FlatAppearance.MouseOverBackColor = InlineCodeBg;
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

			stack = new Panel
			{
				AutoSize = false,
				BackColor = bubbleColor,
				Location = new Point(base.Padding.Left, base.Padding.Top + headerH + 4),
				Width = contentWidth,
				Height = 1,
				TabStop = false
			};
			base.Controls.Add(stack);
			base.Controls.Add(headerBar);
			Render();
		}

		private sealed class FontSet
		{
			public Font Body;
			public Font Bold;
			public Font H1;
			public Font H2;
			public Font H3;
			public Font Code;
			public Font InlineCode;
		}

		private static readonly Dictionary<int, FontSet> SharedFontCache = new Dictionary<int, FontSet>();

		private static FontSet GetOrCreateFontSet(float size)
		{
			int key = (int)Math.Round(size * 10f);
			FontSet set;
			if (!SharedFontCache.TryGetValue(key, out set))
			{
				set = new FontSet
				{
					Body = new Font("Microsoft YaHei UI", size),
					Bold = new Font("Microsoft YaHei UI", size, FontStyle.Bold),
					H1 = new Font("Microsoft YaHei UI", size + 3f, FontStyle.Bold),
					H2 = new Font("Microsoft YaHei UI", size + 2f, FontStyle.Bold),
					H3 = new Font("Microsoft YaHei UI", size + 1f, FontStyle.Bold),
					Code = new Font("Consolas", size),
					InlineCode = new Font("Consolas", Math.Max(8f, size - 0.5f))
				};
				SharedFontCache[key] = set;
			}
			return set;
		}

		private void RebuildFonts()
		{
			FontSet set = GetOrCreateFontSet(baseFontSize);
			bodyFont = set.Body;
			boldFont = set.Bold;
			h1Font = set.H1;
			h2Font = set.H2;
			h3Font = set.H3;
			codeFont = set.Code;
			inlineCodeFont = set.InlineCode;
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				DisposeChildren(stack);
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
					UpdateStreamingBoxHeight();
				}
			}
		}

		public void SetWidth(int width)
		{
			int safeW = Math.Max(180, width);
			int targetContentW = Math.Max(120, safeW - base.Padding.Horizontal);
			if (safeW == base.Width && targetContentW == contentWidth && stack.Width == targetContentW)
			{
				return;
			}
			base.Width = safeW;
			contentWidth = targetContentW;
			stack.Location = new Point(base.Padding.Left, base.Padding.Top + headerBar.Height + 4);
			stack.Width = contentWidth;
			if (streamingBox != null)
			{
				streamingBox.Width = contentWidth;
				UpdateStreamingBoxHeight();
				return;
			}
			// 原地调整现有子控件宽度与高度，不再销毁重建全部 RichTextBox，彻底消除拖动窗口卡顿与 GDI 抖动
			if (stack.Controls.Count == 0)
			{
				Render();
				return;
			}
			stack.SuspendLayout();
			try
			{
				for (int i = 0; i < stack.Controls.Count; i++)
				{
					Control ctrl = stack.Controls[i];
					ctrl.Width = contentWidth;
					RichTextBox rtb = ctrl as RichTextBox;
					if (rtb != null)
					{
						TextBlockMeta meta = rtb.Tag as TextBlockMeta;
						if (meta != null)
						{
							meta.ReportedRectHeight = 0;
						}
						rtb.Height = ComputeExactTextHeight(rtb, contentWidth);
					}
				}
			}
			finally
			{
				stack.ResumeLayout(false);
			}
			RelayoutBlocks();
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
				streamingBox.Tag = new TextBlockMeta { DisplayText = text };
				streamingBox.SetBounds(0, 0, contentWidth, ComputeExactTextHeight(streamingBox, contentWidth));
				streamingBox.ContentsResized += OnTextBlockContentsResized;
				stack.Controls.Add(streamingBox);
				stack.ResumeLayout(false);
				lastStreamText = text;
				streamCachedWidth = contentWidth;
				streamCachedFontSize = baseFontSize;
				RelayoutBlocks();
			}
			else if (!string.Equals(lastStreamText, text, StringComparison.Ordinal))
			{
				bool isAppend = text.Length > lastStreamText.Length && text.StartsWith(lastStreamText, StringComparison.Ordinal);
				string delta = isAppend ? text.Substring(lastStreamText.Length) : null;
				if (isAppend)
				{
					streamingBox.SelectionStart = streamingBox.TextLength;
					streamingBox.SelectionLength = 0;
					streamingBox.AppendText(delta);
				}
				else
				{
					streamingBox.Text = text;
				}
				TextBlockMeta meta = streamingBox.Tag as TextBlockMeta;
				if (meta != null)
				{
					meta.DisplayText = text;
				}
				lastStreamText = text;
				UpdateStreamingBoxHeight(isAppend, delta);
			}
		}

		private void UpdateStreamingBoxHeight()
		{
			UpdateStreamingBoxHeight(false, null);
		}

		private void UpdateStreamingBoxHeight(bool isAppend, string delta)
		{
			if (streamingBox == null || streamingBox.IsDisposed)
			{
				return;
			}
			int h = 0;
			bool geometryStable = (streamCachedWidth == contentWidth && Math.Abs(streamCachedFontSize - baseFontSize) < 0.01f);
			TextBlockMeta meta = streamingBox.Tag as TextBlockMeta;

			// 增量快速路径：当流式为纯末尾追加且窗口宽度/字号未变时，优先使用 RichEdit 实时行高或已报告的 ContentsResized 高度，
			// 避免每帧对数千/万字全文反复调用 TextRenderer.MeasureText（显著降低纯 CPU 界面开销）。
			if (isAppend && geometryStable)
			{
				if (meta != null && meta.ReportedRectHeight > 0 && streamingBox.IsHandleCreated)
				{
					h = Math.Max(bodyFont.Height + 14, meta.ReportedRectHeight + Math.Max(14, (int)(bodyFont.Height * 0.6)));
				}
				else if (lastStreamText.Length > 800 && delta != null)
				{
					int safeWidth = Math.Max(60, contentWidth - 14);
					int approxCharsPerLine = Math.Max(12, safeWidth / Math.Max(6, (int)(bodyFont.Size * 1.15f)));
					int extraLines = 0;
					int runLen = 0;
					for (int i = 0; i < delta.Length; i++)
					{
						if (delta[i] == '\n')
						{
							extraLines++;
							runLen = 0;
						}
						else
						{
							runLen += (delta[i] > 127) ? 2 : 1;
							if (runLen >= approxCharsPerLine)
							{
								extraLines++;
								runLen = 0;
							}
						}
					}
					int lineStep = bodyFont.Height + 4;
					h = Math.Max(streamingBox.Height, streamingBox.Height + extraLines * lineStep);
				}
			}

			if (h <= 0)
			{
				streamingFullMeasureCount++;
				h = MeasureStreamingFastHeight(lastStreamText, contentWidth);
				streamCachedWidth = contentWidth;
				streamCachedFontSize = baseFontSize;
			}

			// 流式追加期只增不轻易缩，防止高度抖动；整段替换或宽度改变允许重新收缩
			if (h > streamingBox.Height || (!isAppend && streamingBox.Height != h) || !geometryStable)
			{
				streamingBox.Height = h;
				RelayoutBlocks();
			}
		}

		private int MeasureStreamingFastHeight(string text, int width)
		{
			string s = string.IsNullOrEmpty(text) ? " " : text;
			Font f = bodyFont;
			Size measured = TextRenderer.MeasureText(
				s,
				f,
				new Size(Math.Max(40, width - 10), int.MaxValue),
				TextFormatFlags.TextBoxControl | TextFormatFlags.WordBreak);
			int hardLines = 1;
			for (int i = 0; i < s.Length; i++)
			{
				if (s[i] == '\n') hardLines++;
			}
			return Math.Max(f.Height + 14, measured.Height + hardLines * 3 + 18);
		}

		public void SetStatus(string text)
		{
			statusLabel.Text = text ?? "";
			statusLabel.Visible = !string.IsNullOrWhiteSpace(statusLabel.Text);
			copyAllButton.Visible = assistant && string.IsNullOrWhiteSpace(statusLabel.Text);
		}

		/// <summary>
		/// 唯一的垂直堆叠排布方法：保证所有文本段与代码块严格首尾相接、留足间距，永不互相遮挡。
		/// </summary>
		private void RelayoutBlocks()
		{
			if (relayouting || IsDisposed)
			{
				return;
			}
			relayouting = true;
			try
			{
				int y = 0;
				for (int i = 0; i < stack.Controls.Count; i++)
				{
					Control ctrl = stack.Controls[i];
					if (ctrl.Width != contentWidth)
					{
						ctrl.Width = contentWidth;
					}
					if (ctrl.Location.X != 0 || ctrl.Location.Y != y)
					{
						ctrl.Location = new Point(0, y);
					}
					y += ctrl.Height;
					if (i < stack.Controls.Count - 1)
					{
						y += BlockGap;
					}
				}
				int stackTop = base.Padding.Top + headerBar.Height + 4;
				if (stack.Location.X != base.Padding.Left || stack.Location.Y != stackTop)
				{
					stack.Location = new Point(base.Padding.Left, stackTop);
				}
				int targetStackH = Math.Max(1, y);
				if (stack.Height != targetStackH)
				{
					stack.Height = targetStackH;
				}
				int targetTotalH = stackTop + targetStackH + base.Padding.Bottom;
				if (base.Height != targetTotalH)
				{
					base.Height = targetTotalH;
					EventHandler handler = HeightChanged;
					if (handler != null)
					{
						handler(this, EventArgs.Empty);
					}
				}
			}
			finally
			{
				relayouting = false;
			}
		}

		private void OnTextBlockContentsResized(object sender, ContentsResizedEventArgs e)
		{
			RichTextBox box = sender as RichTextBox;
			if (box == null || box.IsDisposed)
			{
				return;
			}
			TextBlockMeta meta = box.Tag as TextBlockMeta;
			if (meta != null && e != null)
			{
				meta.ReportedRectHeight = e.NewRectangle.Height;
			}
			int targetH = ComputeExactTextHeight(box, contentWidth);
			// 只在需要增高，或显著高于实际需求时才调整，绝不因为瞬态缩小把字底部切掉
			if (targetH > box.Height || (box.Height - targetH > 24 && box.IsHandleCreated))
			{
				box.Height = targetH;
				RelayoutBlocks();
			}
		}

		/// <summary>
		/// 使用 Win32 RichEdit 原生 EM_FORMATRANGE API 直接查询排版引擎的真实像素高度（100% 包含所有标题、粗体、行内代码、中英混排与高 DPI 缩放），
		/// 并与 ContentsResized / TextRenderer 取安全上界，彻底根除文字下半截被切或末行只露字头的问题。
		/// </summary>
		private static int MeasureRichEditExactPixels(RichTextBox box, int widthPx)
		{
			if (box == null || box.IsDisposed || !box.IsHandleCreated || box.TextLength == 0)
			{
				return 0;
			}
			try
			{
				using (Graphics g = box.CreateGraphics())
				{
					float dpiX = g.DpiX > 0 ? g.DpiX : 96f;
					float dpiY = g.DpiY > 0 ? g.DpiY : 96f;
					int wTwips = Math.Max(600, (int)Math.Floor((Math.Max(40, widthPx - 4)) * 1440.0 / dpiX));
					int maxHTwips = 500000;

					RECT rc = new RECT { Left = 0, Top = 0, Right = wTwips, Bottom = maxHTwips };
					FORMATRANGE fmt = new FORMATRANGE
					{
						rc = rc,
						rcPage = rc,
						chrg = new CHARRANGE { cpMin = 0, cpMax = -1 }
					};
					IntPtr hdc = g.GetHdc();
					try
					{
						fmt.hdc = hdc;
						fmt.hdcTarget = hdc;
						SendMessage(box.Handle, EM_FORMATRANGE, IntPtr.Zero, ref fmt);
						int bottomTwips = fmt.rc.Bottom;
						SendMessage(box.Handle, EM_FORMATRANGE, IntPtr.Zero, IntPtr.Zero);
						if (bottomTwips > 0)
						{
							return (int)Math.Ceiling(bottomTwips * dpiY / 1440.0) + 10;
						}
					}
					finally
					{
						g.ReleaseHdc(hdc);
					}
				}
			}
			catch
			{
			}
			return 0;
		}

		private int ComputeExactTextHeight(RichTextBox box, int width)
		{
			TextBlockMeta meta = box.Tag as TextBlockMeta;
			string text = (meta != null && meta.DisplayText != null) ? meta.DisplayText : (box.Text ?? "");
			bool hasHeading = meta != null && meta.HasHeading;
			bool hasSpans = meta != null && meta.HasFormattedSpans;

			Font lineFont = hasHeading ? h2Font : (hasSpans ? boldFont : (box.Font ?? bodyFont));
			int singleLineSafe = Math.Max(lineFont.Height, bodyFont.Height) + 12;

			// 基准 1：Win32 EM_FORMATRANGE 真实排版像素高度（最高精度权威值）
			int formatRangeHeight = MeasureRichEditExactPixels(box, width);

			// 基准 2：RichEdit ContentsResized 报告的内容矩形高度 + 完整底部保护边
			int reportedHeight = 0;
			if (meta != null && meta.ReportedRectHeight > 0)
			{
				reportedHeight = meta.ReportedRectHeight + Math.Max(12, (int)(lineFont.Height * 0.55));
			}

			// 基准 3：TextRenderer 精确换行测量（句柄未创建前的初值 & 兜底）
			Size measured = TextRenderer.MeasureText(
				text.Length == 0 ? " " : text,
				lineFont,
				new Size(Math.Max(40, width - 8), int.MaxValue),
				TextFormatFlags.TextBoxControl | TextFormatFlags.WordBreak);
			int hardLines = 1;
			for (int i = 0; i < text.Length; i++)
			{
				if (text[i] == '\n') hardLines++;
			}
			int estHeight = Math.Max(singleLineSafe, measured.Height + hardLines * 4 + 14);

			if (formatRangeHeight > 0)
			{
				return Math.Max(singleLineSafe, Math.Max(formatRangeHeight, reportedHeight));
			}
			if (reportedHeight > 0)
			{
				return Math.Max(singleLineSafe, Math.Max(reportedHeight, estHeight));
			}
			return estHeight;
		}

		private void Render()
		{
			streamingBox = null;
			stack.SuspendLayout();
			DisposeChildren(stack);
			stack.Controls.Clear();
			List<ContentSegment> list = ParseSegments(SanitizeDisplayText(rawContent, false));
			foreach (ContentSegment item in list)
			{
				Control control;
				if (item.IsCode)
				{
					control = CreateCodeBlock(item, contentWidth);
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
					bool hasHeading = spans != null && spans.Exists((FormatSpan sp) => sp.Kind == SpanKind.Heading1 || sp.Kind == SpanKind.Heading2 || sp.Kind == SpanKind.Heading3);
					bool hasSpans = assistant && spans != null && spans.Count > 0;

					RichTextBox richTextBox = CreateSelectableText(displayText, bubbleColor);
					richTextBox.Tag = new TextBlockMeta
					{
						DisplayText = displayText,
						HasHeading = hasHeading,
						HasFormattedSpans = hasSpans
					};
					if (hasSpans)
					{
						ApplyMarkdownFormatting(richTextBox, spans);
					}
					int initH = ComputeExactTextHeight(richTextBox, contentWidth);
					richTextBox.SetBounds(0, 0, contentWidth, initH);
					richTextBox.ContentsResized += OnTextBlockContentsResized;
					richTextBox.HandleCreated += delegate(object s, EventArgs e)
					{
						RichTextBox box = s as RichTextBox;
						if (box != null && !box.IsDisposed)
						{
							box.BeginInvoke(new Action(delegate
							{
								if (!box.IsDisposed)
								{
									int h = ComputeExactTextHeight(box, contentWidth);
									if (h > box.Height)
									{
										box.Height = h;
										RelayoutBlocks();
									}
								}
							}));
						}
					};
					control = richTextBox;
				}
				stack.Controls.Add(control);
			}
			stack.ResumeLayout(false);
			RelayoutBlocks();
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
			int codeH = MeasureCodeHeight(code, font, 640);
			Size btnSz = TextRenderer.MeasureText("复制代码", SmallUiFont);
			int btnW = Math.Max(82, btnSz.Width + 24);
			int btnH = Math.Max(26, btnSz.Height + 10);
			int headerH = Math.Max(34, btnH + 8);
			Panel card = new Panel
			{
				Width = width,
				Height = headerH + codeH,
				BackColor = InlineCodeBg,
				Padding = new Padding(0)
			};
			Panel bar = new Panel
			{
				Dock = DockStyle.Top,
				Height = headerH,
				BackColor = InlineCodeBg,
				Padding = new Padding(10, 4, 8, 4)
			};
			string langText = string.IsNullOrWhiteSpace(segment.Language) ? "代码" : segment.Language;
			Label langLabel = new Label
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
				BackColor = Color.White,
				Cursor = Cursors.Hand,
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
			RichTextBox codeBox = new RichTextBox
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
			bar.Controls.Add(langLabel);
			bar.Controls.Add(copy);
			string normalizedLang = (segment.Language ?? "").Trim().ToLowerInvariant();
			bool isNonRunnableTextBlock =
				normalizedLang == "text" || normalizedLang == "plaintext" || normalizedLang == "txt" ||
				normalizedLang == "log" || normalizedLang == "output" || normalizedLang == "console" ||
				normalizedLang == "error" || normalizedLang == "diff" || normalizedLang == "markdown" || normalizedLang == "md";
			if (!string.IsNullOrWhiteSpace(code) && !isNonRunnableTextBlock)
			{
				Panel spacer = new Panel
				{
					Dock = DockStyle.Right,
					Width = 6,
					BackColor = Color.Transparent
				};
				Size runSz = TextRenderer.MeasureText("预览", SmallUiFont);
				int runW = Math.Max(60, runSz.Width + 22);
				string capturedLang = segment.Language ?? "";
				Button runBtn = new Button
				{
					Text = "预览",
					Dock = DockStyle.Right,
					Width = runW,
					FlatStyle = FlatStyle.Flat,
					BackColor = Color.FromArgb(15, 118, 110),
					Cursor = Cursors.Hand,
					ForeColor = Color.White,
					Font = SmallUiFont
				};
				runBtn.FlatAppearance.BorderColor = Color.FromArgb(15, 118, 110);
				runBtn.Click += delegate
				{
					Action<string, string> handler = RunCodeRequested;
					if (handler != null)
					{
						handler(capturedLang, code);
					}
				};
				bar.Controls.Add(spacer);
				bar.Controls.Add(runBtn);
			}
			card.Controls.Add(codeBox);
			card.Controls.Add(bar);
			return card;
		}

		private static int MeasureCodeHeight(string text, Font font, int maxHeight)
		{
			string[] array = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			int val = Math.Max(1, array.Length) * (font.Height + 4) + 18;
			return Math.Min(maxHeight, Math.Max(40, val));
		}

		// 全局共享单一右键菜单，避免长对话反复 new ContextMenuStrip() 造成 Win32 GDI/USER 句柄泄漏
		private static ContextMenuStrip sharedCopyMenu;

		private static ContextMenuStrip CreateCopyMenu()
		{
			if (sharedCopyMenu == null || sharedCopyMenu.IsDisposed)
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
				sharedCopyMenu = menu;
			}
			return sharedCopyMenu;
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

		private static void DisposeChildren(Control parent)
		{
			for (int i = parent.Controls.Count - 1; i >= 0; i--)
			{
				Control control = parent.Controls[i];
				DetachSharedMenus(control);
				parent.Controls.RemoveAt(i);
				control.Dispose();
			}
		}

		private static void DetachSharedMenus(Control ctrl)
		{
			if (ctrl == null) return;
			if (ctrl.ContextMenuStrip == sharedCopyMenu)
			{
				ctrl.ContextMenuStrip = null;
			}
			foreach (Control child in ctrl.Controls)
			{
				DetachSharedMenus(child);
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
