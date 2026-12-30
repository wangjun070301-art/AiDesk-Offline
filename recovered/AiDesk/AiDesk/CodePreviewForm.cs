using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AiDesk
{
	/// <summary>
	/// 跟踪 Windows IME 组合态的输入框，防止中文输入法按回车选词时误发送交互输入。
	/// </summary>
	internal sealed class ImeSafeTextBox : TextBox
	{
		private const int WM_IME_STARTCOMPOSITION = 0x010D;
		private const int WM_IME_ENDCOMPOSITION = 0x010E;
		private const int WM_IME_COMPOSITION = 0x010F;

		public bool IsImeComposing { get; private set; }

		protected override void WndProc(ref Message m)
		{
			if (m.Msg == WM_IME_STARTCOMPOSITION)
			{
				IsImeComposing = true;
			}
			else if (m.Msg == WM_IME_ENDCOMPOSITION)
			{
				IsImeComposing = false;
			}
			base.WndProc(ref m);
		}
	}

	internal sealed class ImeSafeRichTextBox : RichTextBox
	{
		private const int WM_IME_STARTCOMPOSITION = 0x010D;
		private const int WM_IME_ENDCOMPOSITION = 0x010E;

		public bool IsImeComposing { get; private set; }

		protected override void WndProc(ref Message m)
		{
			if (m.Msg == WM_IME_STARTCOMPOSITION)
			{
				IsImeComposing = true;
			}
			else if (m.Msg == WM_IME_ENDCOMPOSITION)
			{
				IsImeComposing = false;
			}
			base.WndProc(ref m);
		}
	}

	/// <summary>
	/// 内置多语言代码效果预览窗（v4.4.7）：
	/// - 分离“查看源码”与“允许运行”：打开窗口不自动执行任何代码或网页；
	/// - 显式语言切换、显式输入模式（无需输入 / 预置后 EOF / 逐行交互）、独立 EOF 与停止按钮；
	/// - 运行中 50ms 批量节流刷屏 + 智能跟随滚动（上滚看旧日志时不抢滚动条）+ IME 防回车误发；
	/// - 失败快照绑定（改代码后不把旧报错配给新代码），请 AI 分析时经主窗确认并隔离草稿/附件；
	/// - 小屏高缩放（1366x768 @ 175%）工作区钳位、工具栏双行自动折行、极窄宽自动切单栏页签。
	/// </summary>
	internal sealed class CodePreviewForm : Form
	{
		private const int MaxPendingConsoleChars = 128 * 1024;
		private const long MaxDecodedImagePixels = 8000000L;

		[DllImport("user32.dll")]
		private static extern int GetScrollPos(IntPtr hWnd, int nBar);
		[DllImport("user32.dll")]
		private static extern bool GetScrollRange(IntPtr hWnd, int nBar, out int lpMinPos, out int lpMaxPos);
		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wp, string lp);
		private const int SB_VERT = 1;
		private const int EM_SETCUEBANNER = 0x1501;

		private sealed class ConsoleChunk
		{
			public long RunId;
			public string Text;
			public bool IsError;
			public Color OverrideColor;
		}

		private readonly string appRoot;
		private readonly string rawLanguage;
		private readonly string sourceConversationId;
		private readonly Func<PreviewFixRequest, Task<bool>> onRequestAiFix;
		private readonly Func<long, bool> tryAcquireRunSlot;
		private readonly Action<long> releaseRunSlot;
		private readonly bool policyAllowsRun;
		private readonly CodePreviewRunner runner;

		private float dpiScale = 1f;
		private CancellationTokenSource runCts;
		private bool isRunning;
		private bool isStopping;
		private long activeRunId;
		private long heldSlotRunId;
		private CodePreviewResult lastResult;
		private string lastRunCodeSnapshot;
		private string failedCodeSnapshot;
		private long failedRunId;
		private bool codeModifiedAfterFail;
		private string authorizedRiskSnapshotKey;
		private string expectedHtmlUri;
		private long expectedWebRunId;

		private List<string> previewImages = new List<string>();
		private int currentImageIndex;
		private Image currentBitmap;

		private readonly object consoleQueueLock = new object();
		private readonly Queue<ConsoleChunk> consoleQueue = new Queue<ConsoleChunk>();
		private int queuedConsoleChars;
		private bool firstChunkFlushedForRun;
		private readonly System.Windows.Forms.Timer consoleFlushTimer = new System.Windows.Forms.Timer { Interval = 50 };

		private Panel topBar;
		private ComboBox langCombo;
		private ComboBox inputModeCombo;
		private Button runButton;
		private Button stopButton;
		private Button copyCodeButton;
		private Button openBrowserButton;
		private Button fixWithAiButton;
		private Label statusLabel;

		private Panel mainBodyHost;
		private SplitContainer split;
		private TabControl narrowTabs;
		private TabPage narrowCodePage;
		private TabPage narrowOutputPage;
		private bool isNarrowLayout;

		private TextBox codeEditor;
		private TabControl outputTabs;
		private TabPage consoleTab;
		private TabPage visualTab;
		private ImeSafeRichTextBox consoleBox;
		private int consoleInputStartIndex;
		private WebBrowser webBrowser;
		private Panel imagePanel;
		private PictureBox pictureBox;
		private Label imageErrorLabel;
		private Panel imageNavBar;
		private Button prevImgBtn;
		private Button nextImgBtn;
		private Label imgIndexLabel;

		private Panel stdinPanel;
		private Label stdinTitle;
		private Panel inputRow;
		private ImeSafeTextBox stdinBox;
		private Button sendStdinButton;
		private Button eofStdinButton;

		private bool suppressComboEvents;

		internal int RunInvocationCountForTest { get; private set; }
		internal int WebNavigationCountForTest { get; private set; }

		public CodePreviewForm(
			string appRoot,
			string language,
			string code,
			string sourceConversationId,
			Func<PreviewFixRequest, Task<bool>> onRequestAiFix,
			Func<long, bool> tryAcquireRunSlot,
			Action<long> releaseRunSlot,
			bool policyAllowsRun)
		{
			this.appRoot = appRoot ?? "";
			this.rawLanguage = language ?? "";
			this.sourceConversationId = sourceConversationId ?? "";
			this.onRequestAiFix = onRequestAiFix;
			this.tryAcquireRunSlot = tryAcquireRunSlot;
			this.releaseRunSlot = releaseRunSlot;
			this.policyAllowsRun = policyAllowsRun;
			this.runner = new CodePreviewRunner(this.appRoot);

			using (Graphics g = CreateGraphics())
			{
				dpiScale = Math.Max(1f, g.DpiX / 96f);
			}

			PreviewLanguage initialLang = CodePreviewRunner.NormalizeLanguage(rawLanguage, code);
			PreviewRenderKind initialKind = CodePreviewRunner.DetectRenderKind(initialLang, code);
			PreviewInputMode initialInputMode = CodePreviewRunner.RecommendInputMode(initialLang, initialKind, code);

			Text = "代码效果预览 - " + CodePreviewRunner.GetLanguageDisplayName(initialLang, initialKind);
			StartPosition = FormStartPosition.CenterParent;
			BackColor = Color.FromArgb(245, 247, 249);
			Font = new Font("Microsoft YaHei UI", 9f);
			KeyPreview = true;

			ApplyScreenClampedBounds();
			BuildUi(initialLang, initialInputMode, code ?? "");
			LayoutTopBar();
			UpdateResponsiveBodyLayout();
			RefreshCapabilityUi();

			consoleFlushTimer.Tick += delegate { FlushConsoleQueue(); };
			consoleFlushTimer.Start();

			Resize += delegate
			{
				LayoutTopBar();
				UpdateResponsiveBodyLayout();
			};

			FormClosing += delegate
			{
				consoleFlushTimer.Stop();
				CancelActiveRun();
				ReleaseRunSlotIfHeld();
				DisposeCurrentBitmap();
				runner.Dispose();
			};

			Shown += delegate
			{
				ApplyScreenClampedBounds();
				LayoutTopBar();
				UpdateResponsiveBodyLayout();
				RefreshCapabilityUi();
				// A: 打开预览仅展示源码与本机能力，绝不自动启动编译器、解释器或活动网页
			};
		}

		private int S(int px)
		{
			return (int)Math.Round(px * dpiScale);
		}

		private void ApplyScreenClampedBounds()
		{
			Rectangle wa = Screen.FromControl(this).WorkingArea;
			int minW = Math.Min(S(500), Math.Max(360, wa.Width - 32));
			int minH = Math.Min(S(380), Math.Max(300, wa.Height - 32));
			MinimumSize = new Size(minW, minH);

			int prefW = Math.Min(S(1020), Math.Max(minW, wa.Width - 48));
			int prefH = Math.Min(S(660), Math.Max(minH, wa.Height - 48));
			if (Width < minW || Width > wa.Width || Height < minH || Height > wa.Height || !IsHandleCreated)
			{
				Size = new Size(prefW, prefH);
			}
		}

		private void BuildUi(PreviewLanguage initialLang, PreviewInputMode initialInputMode, string initialCode)
		{
			Font uiBtnFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
			Font uiPlainFont = new Font("Microsoft YaHei UI", 9f);
			int btnH = Math.Max(S(28), TextRenderer.MeasureText("运行", uiBtnFont).Height + S(10));

			topBar = new Panel
			{
				Dock = DockStyle.Top,
				Height = btnH + S(16),
				BackColor = Color.White
			};

			langCombo = new ComboBox
			{
				DropDownStyle = ComboBoxStyle.DropDownList,
				Font = uiPlainFont,
				Width = S(112),
				TabIndex = 0
			};
			langCombo.Items.AddRange(new object[] { "Python", "C#", "Java", "HTML/SVG", "C++", "C", "仅查看源码" });
			SelectLanguageCombo(initialLang);
			langCombo.SelectedIndexChanged += delegate
			{
				if (suppressComboEvents) return;
				authorizedRiskSnapshotKey = null;
				RefreshCapabilityUi();
				UpdateInputPanelVisibility();
				LayoutTopBar();
			};

			inputModeCombo = new ComboBox
			{
				DropDownStyle = ComboBoxStyle.DropDownList,
				Font = uiPlainFont,
				Width = S(108),
				TabIndex = 1
			};
			inputModeCombo.Items.AddRange(new object[] { "无需输入", "预置输入", "逐行交互" });
			SelectInputModeCombo(initialInputMode);
			inputModeCombo.SelectedIndexChanged += delegate
			{
				if (suppressComboEvents) return;
				authorizedRiskSnapshotKey = null;
				UpdateInputPanelVisibility();
			};

			runButton = MakeAutoBtn("▶ 运行", btnH, uiBtnFont, Color.FromArgb(15, 118, 110), Color.White, async delegate { await RunPreviewAsync(); });
			runButton.TabIndex = 2;

			stopButton = MakeAutoBtn("■ 停止", btnH, uiBtnFont, Color.FromArgb(220, 38, 38), Color.White, delegate { CancelActiveRun(); });
			stopButton.Enabled = false;
			stopButton.TabIndex = 3;

			copyCodeButton = MakeAutoBtn("复制源码", btnH, uiPlainFont, Color.White, Color.FromArgb(40, 50, 55), delegate
			{
				try
				{
					Clipboard.SetText(codeEditor.Text ?? "");
					SetStatusText("已复制预览代码到剪贴板");
				}
				catch
				{
				}
			});
			copyCodeButton.TabIndex = 4;

			openBrowserButton = MakeAutoBtn("外部浏览器", btnH, uiPlainFont, Color.White, Color.FromArgb(40, 50, 55), delegate
			{
				if (!policyAllowsRun)
				{
					SetStatusText("只读策略下已禁止外部浏览器打开");
					return;
				}
				if (lastResult != null && !string.IsNullOrEmpty(lastResult.HtmlFilePath) && File.Exists(lastResult.HtmlFilePath))
				{
					try
					{
						Process.Start(new ProcessStartInfo(lastResult.HtmlFilePath) { UseShellExecute = true });
						SetStatusText("已在外部浏览器打开（外部页面需手动关闭）");
					}
					catch (Exception ex)
					{
						SetStatusText("外部打开失败：" + ex.Message);
					}
				}
			});
			openBrowserButton.Visible = (initialLang == PreviewLanguage.Html && policyAllowsRun);
			openBrowserButton.TabIndex = 5;

			fixWithAiButton = MakeAutoBtn("请 AI 分析", btnH, uiBtnFont, Color.FromArgb(234, 88, 12), Color.White, async delegate { await OnFixWithAiClickedAsync(); });
			fixWithAiButton.Enabled = false;
			fixWithAiButton.Visible = (onRequestAiFix != null);
			fixWithAiButton.TabIndex = 6;

			statusLabel = new Label
			{
				Text = "仅查看源码 · 点击“运行”后执行",
				AutoSize = false,
				Height = btnH,
				TextAlign = ContentAlignment.MiddleLeft,
				AutoEllipsis = true,
				ForeColor = Color.FromArgb(75, 88, 96),
				Font = uiPlainFont
			};

			topBar.Controls.Add(langCombo);
			topBar.Controls.Add(inputModeCombo);
			topBar.Controls.Add(runButton);
			topBar.Controls.Add(stopButton);
			topBar.Controls.Add(copyCodeButton);
			topBar.Controls.Add(openBrowserButton);
			topBar.Controls.Add(fixWithAiButton);
			topBar.Controls.Add(statusLabel);

			// 底部精简输入区：逐行交互仅保留单行输入框+发送按钮（Ctrl+D 可发 EOF），无冗余提示栏
			int labelH = Math.Max(S(18), TextRenderer.MeasureText("预置输入", uiPlainFont).Height + S(2));
			int inputRowH = Math.Max(S(30), TextRenderer.MeasureText("发送", uiBtnFont).Height + S(8));
			stdinPanel = new Panel
			{
				Dock = DockStyle.Bottom,
				Height = inputRowH + S(12),
				BackColor = Color.White,
				Padding = new Padding(S(10), S(6), S(10), S(6))
			};
			stdinTitle = new Label
			{
				Text = "预置输入（每行一条）：",
				Dock = DockStyle.Top,
				Height = labelH,
				Visible = false,
				AutoEllipsis = true,
				ForeColor = Color.FromArgb(90, 102, 110),
				Font = new Font("Microsoft YaHei UI", 8.5f)
			};
			inputRow = new Panel
			{
				Dock = DockStyle.Fill,
				Padding = new Padding(0)
			};
			eofStdinButton = MakeAutoBtn("EOF", inputRowH - S(2), uiPlainFont, Color.White, Color.FromArgb(55, 65, 81), delegate { OnSendEofClicked(); });
			eofStdinButton.Dock = DockStyle.Right;
			eofStdinButton.Visible = false;
			eofStdinButton.Enabled = false;

			sendStdinButton = MakeAutoBtn("发送", inputRowH - S(2), uiBtnFont, Color.FromArgb(37, 99, 235), Color.White, delegate { SubmitInteractiveStdin(); });
			sendStdinButton.Dock = DockStyle.Right;
			sendStdinButton.Enabled = false;
			Panel sendGap = new Panel { Dock = DockStyle.Right, Width = S(6), BackColor = Color.Transparent };

			stdinBox = new ImeSafeTextBox
			{
				Dock = DockStyle.Fill,
				Font = new Font("Consolas", 10f),
				BorderStyle = BorderStyle.FixedSingle
			};
			stdinBox.HandleCreated += delegate
			{
				try { SendMessage(stdinBox.Handle, EM_SETCUEBANNER, (IntPtr)1, "输入内容按回车发送给程序（Ctrl+D 结束输入）"); } catch { }
			};
			stdinBox.KeyDown += delegate(object sender, KeyEventArgs e)
			{
				if (GetSelectedInputMode() == PreviewInputMode.InteractiveLine)
				{
					if (e.Control && e.KeyCode == Keys.D)
					{
						e.SuppressKeyPress = true;
						OnSendEofClicked();
						return;
					}
					if (e.KeyCode == Keys.Enter)
					{
						if (stdinBox.IsImeComposing) return;
						e.SuppressKeyPress = true;
						SubmitInteractiveStdin();
					}
				}
			};
			inputRow.Controls.Add(stdinBox);
			inputRow.Controls.Add(sendGap);
			inputRow.Controls.Add(sendStdinButton);

			stdinPanel.Controls.Add(inputRow);
			stdinPanel.Controls.Add(stdinTitle);

			// 主体容器：宽屏双栏，窄屏自动切单栏页签
			mainBodyHost = new Panel
			{
				Dock = DockStyle.Fill,
				BackColor = Color.FromArgb(228, 234, 238)
			};

			split = new SplitContainer
			{
				Dock = DockStyle.Fill,
				Orientation = Orientation.Vertical,
				SplitterWidth = S(6),
				BackColor = Color.FromArgb(228, 234, 238)
			};

			narrowTabs = new TabControl
			{
				Dock = DockStyle.Fill,
				Visible = false,
				Font = uiPlainFont
			};
			narrowCodePage = new TabPage("代码编辑");
			narrowOutputPage = new TabPage("运行结果");
			narrowTabs.TabPages.Add(narrowCodePage);
			narrowTabs.TabPages.Add(narrowOutputPage);

			codeEditor = new TextBox
			{
				Dock = DockStyle.Fill,
				Multiline = true,
				ScrollBars = ScrollBars.Both,
				WordWrap = false,
				AcceptsTab = true,
				AcceptsReturn = true,
				BackColor = Color.FromArgb(26, 32, 36),
				ForeColor = Color.FromArgb(232, 238, 242),
				Font = new Font("Consolas", 10f),
				BorderStyle = BorderStyle.None,
				Text = initialCode.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n")
			};
			codeEditor.TextChanged += delegate
			{
				authorizedRiskSnapshotKey = null;
				if (failedRunId > 0 && !codeModifiedAfterFail)
				{
					codeModifiedAfterFail = true;
					SetStatusText("代码已修改（上次报错基于旧版快照，可重跑验证）");
				}
			};

			outputTabs = new TabControl
			{
				Dock = DockStyle.Fill,
				Font = uiPlainFont
			};
			consoleTab = new TabPage("控制台输出");
			visualTab = new TabPage("图形 / 网页预览");

			consoleBox = new ImeSafeRichTextBox
			{
				Dock = DockStyle.Fill,
				ReadOnly = true,
				BorderStyle = BorderStyle.None,
				BackColor = Color.FromArgb(20, 24, 28),
				ForeColor = Color.FromArgb(226, 232, 240),
				Font = new Font("Consolas", 10f),
				WordWrap = true
			};
			consoleBox.KeyDown += OnConsoleKeyDown;
			consoleBox.KeyPress += OnConsoleKeyPress;
			consoleTab.Controls.Add(consoleBox);

			webBrowser = new WebBrowser
			{
				Dock = DockStyle.Fill,
				AllowWebBrowserDrop = false,
				IsWebBrowserContextMenuEnabled = true,
				ScriptErrorsSuppressed = true,
				Visible = false
			};
			webBrowser.NewWindow += delegate(object sender, System.ComponentModel.CancelEventArgs e)
			{
				e.Cancel = true;
			};
			webBrowser.Navigating += delegate(object sender, WebBrowserNavigatingEventArgs e)
			{
				string targetUrl = e.Url != null ? e.Url.AbsoluteUri : "";
				if (string.Equals(targetUrl, "about:blank", StringComparison.OrdinalIgnoreCase))
				{
					return;
				}
				if (!policyAllowsRun || string.IsNullOrEmpty(expectedHtmlUri) ||
					!string.Equals(targetUrl, expectedHtmlUri, StringComparison.OrdinalIgnoreCase))
				{
					e.Cancel = true;
					SetStatusText("已拦截范围外的页面跳转：" + targetUrl);
				}
			};
			webBrowser.DocumentCompleted += delegate(object sender, WebBrowserDocumentCompletedEventArgs e)
			{
				if (IsDisposed || expectedWebRunId != activeRunId) return;
				string completedUrl = e.Url != null ? e.Url.AbsoluteUri : "";
				if (!string.IsNullOrEmpty(expectedHtmlUri) &&
					string.Equals(completedUrl, expectedHtmlUri, StringComparison.OrdinalIgnoreCase))
				{
					SetStatusText("网页顶层文档已载入（交互与脚本效果以页面实测为准）");
				}
			};

			imagePanel = new Panel
			{
				Dock = DockStyle.Fill,
				BackColor = Color.White,
				Visible = false
			};
			imageNavBar = new Panel
			{
				Dock = DockStyle.Top,
				Height = btnH + S(10),
				BackColor = Color.FromArgb(245, 247, 250),
				Visible = false
			};
			prevImgBtn = MakeAutoBtn("上一张", btnH, uiPlainFont, Color.White, Color.FromArgb(40, 50, 55), delegate { ShowPreviewImage(currentImageIndex - 1); });
			prevImgBtn.Location = new Point(S(8), S(5));
			imgIndexLabel = new Label
			{
				Text = "1 / 1",
				Location = new Point(prevImgBtn.Right + S(6), S(5)),
				Width = S(68),
				Height = btnH,
				TextAlign = ContentAlignment.MiddleCenter
			};
			nextImgBtn = MakeAutoBtn("下一张", btnH, uiPlainFont, Color.White, Color.FromArgb(40, 50, 55), delegate { ShowPreviewImage(currentImageIndex + 1); });
			nextImgBtn.Location = new Point(imgIndexLabel.Right + S(6), S(5));
			imageNavBar.Controls.Add(prevImgBtn);
			imageNavBar.Controls.Add(imgIndexLabel);
			imageNavBar.Controls.Add(nextImgBtn);

			imageErrorLabel = new Label
			{
				Dock = DockStyle.Top,
				Height = S(28),
				Visible = false,
				ForeColor = Color.FromArgb(185, 28, 28),
				BackColor = Color.FromArgb(254, 242, 242),
				TextAlign = ContentAlignment.MiddleLeft,
				Padding = new Padding(S(8), 0, S(8), 0)
			};

			pictureBox = new PictureBox
			{
				Dock = DockStyle.Fill,
				SizeMode = PictureBoxSizeMode.Zoom,
				BackColor = Color.White
			};
			imagePanel.Controls.Add(pictureBox);
			imagePanel.Controls.Add(imageErrorLabel);
			imagePanel.Controls.Add(imageNavBar);

			visualTab.Controls.Add(webBrowser);
			visualTab.Controls.Add(imagePanel);

			outputTabs.TabPages.Add(consoleTab);
			outputTabs.TabPages.Add(visualTab);

			split.Panel1.Controls.Add(codeEditor);
			split.Panel2.Controls.Add(outputTabs);

			mainBodyHost.Controls.Add(split);
			mainBodyHost.Controls.Add(narrowTabs);

			Controls.Add(mainBodyHost);
			Controls.Add(stdinPanel);
			Controls.Add(topBar);

			UpdateInputPanelVisibility();
		}

		private void UpdateResponsiveBodyLayout()
		{
			if (mainBodyHost == null || split == null || narrowTabs == null) return;
			bool shouldBeNarrow = ClientSize.Width < S(620);
			if (shouldBeNarrow != isNarrowLayout)
			{
				isNarrowLayout = shouldBeNarrow;
				if (isNarrowLayout)
				{
					split.Visible = false;
					if (codeEditor.Parent != narrowCodePage) narrowCodePage.Controls.Add(codeEditor);
					if (outputTabs.Parent != narrowOutputPage) narrowOutputPage.Controls.Add(outputTabs);
					narrowTabs.Visible = true;
				}
				else
				{
					narrowTabs.Visible = false;
					if (codeEditor.Parent != split.Panel1) split.Panel1.Controls.Add(codeEditor);
					if (outputTabs.Parent != split.Panel2) split.Panel2.Controls.Add(outputTabs);
					split.Visible = true;
				}
			}
			if (!isNarrowLayout && split.Width > S(240))
			{
				try
				{
					int half = split.Width / 2;
					int minPane = Math.Min(S(200), split.Width / 3);
					split.SplitterDistance = Math.Max(minPane, Math.Min(split.Width - minPane, half));
				}
				catch
				{
				}
			}
		}

		private void LayoutTopBar()
		{
			if (topBar == null || langCombo == null || runButton == null) return;
			int padX = S(10);
			int padY = S(7);
			int gap = S(6);
			int rowH = Math.Max(runButton.Height, langCombo.Height);
			int maxRight = Math.Max(S(280), topBar.ClientSize.Width - padX);

			// 第一行优先保留核心运行控制：语言、输入模式、运行、停止
			int x = padX;
			int y = padY;
			Control[] controls = new Control[]
			{
				langCombo,
				inputModeCombo,
				runButton,
				stopButton,
				copyCodeButton,
				openBrowserButton,
				fixWithAiButton
			};

			for (int i = 0; i < controls.Length; i++)
			{
				Control c = controls[i];
				if (c == null || !c.Visible) continue;
				if (x > padX && x + c.Width > maxRight)
				{
					x = padX;
					y += rowH + S(6);
				}
				int cy = y + Math.Max(0, (rowH - c.Height) / 2);
				c.Location = new Point(x, cy);
				x = c.Right + gap;
			}

			// 状态标签：当前行剩余空间 >= 180px 则同行，否则单独折到下一行避免裁切
			int remainW = maxRight - x;
			if (remainW < S(180))
			{
				x = padX;
				y += rowH + S(4);
				statusLabel.Location = new Point(x, y);
				statusLabel.Width = Math.Max(S(160), maxRight - x);
				statusLabel.Height = S(22);
			}
			else
			{
				statusLabel.Location = new Point(x + S(4), y);
				statusLabel.Width = Math.Max(S(120), remainW - S(4));
				statusLabel.Height = rowH;
			}

			int desiredH = statusLabel.Bottom + padY;
			if (topBar.Height != desiredH)
			{
				topBar.Height = desiredH;
			}
		}

		private void UpdateInputPanelVisibility()
		{
			if (stdinPanel == null) return;
			PreviewLanguage lang = GetSelectedLanguage();
			PreviewInputMode mode = GetSelectedInputMode();
			// 仅在“预置输入”模式展示底部多行输入框；逐行交互直接在黑色控制台内敲字回车，界面零多余控件
			if (lang == PreviewLanguage.Unknown || lang == PreviewLanguage.Html || mode != PreviewInputMode.PresetThenEof)
			{
				stdinPanel.Visible = false;
				return;
			}

			stdinPanel.Visible = true;
			stdinTitle.Visible = true;
			stdinTitle.Text = "预置输入（每行一条）：";
			stdinBox.Multiline = true;
			stdinBox.ScrollBars = ScrollBars.Vertical;
			stdinBox.AcceptsReturn = true;
			sendStdinButton.Visible = false;
			eofStdinButton.Visible = false;
			stdinPanel.Height = S(84);
		}

		private void RefreshCapabilityUi()
		{
			PreviewLanguage lang = GetSelectedLanguage();
			string code = codeEditor != null ? codeEditor.Text : "";
			PreviewRenderKind kind = CodePreviewRunner.DetectRenderKind(lang, code);
			Text = "代码效果预览 - " + CodePreviewRunner.GetLanguageDisplayName(lang, kind);

			openBrowserButton.Visible = (lang == PreviewLanguage.Html && policyAllowsRun);
			PreviewCapability cap = runner.ProbeCapability(lang, kind);

			if (!policyAllowsRun)
			{
				runButton.Enabled = false;
				SetStatusText("仅查看 · 当前策略不允许执行代码或活动网页");
			}
			else if (!cap.CanRun)
			{
				runButton.Enabled = false;
				SetStatusText(cap.StatusSummary + (string.IsNullOrEmpty(cap.MissingRequirement) ? "" : ("（" + cap.MissingRequirement + "）")));
			}
			else
			{
				runButton.Enabled = !isRunning && !isStopping;
				SetStatusText(cap.StatusSummary + " · 点击“运行”后执行");
			}
			LayoutTopBar();
		}

		private void SelectLanguageCombo(PreviewLanguage lang)
		{
			suppressComboEvents = true;
			try
			{
				switch (lang)
				{
					case PreviewLanguage.Python: langCombo.SelectedIndex = 0; break;
					case PreviewLanguage.CSharp: langCombo.SelectedIndex = 1; break;
					case PreviewLanguage.Java: langCombo.SelectedIndex = 2; break;
					case PreviewLanguage.Html: langCombo.SelectedIndex = 3; break;
					case PreviewLanguage.Cpp: langCombo.SelectedIndex = 4; break;
					case PreviewLanguage.C: langCombo.SelectedIndex = 5; break;
					default: langCombo.SelectedIndex = 6; break;
				}
			}
			finally
			{
				suppressComboEvents = false;
			}
		}

		private PreviewLanguage GetSelectedLanguage()
		{
			if (langCombo == null) return PreviewLanguage.Unknown;
			switch (langCombo.SelectedIndex)
			{
				case 0: return PreviewLanguage.Python;
				case 1: return PreviewLanguage.CSharp;
				case 2: return PreviewLanguage.Java;
				case 3: return PreviewLanguage.Html;
				case 4: return PreviewLanguage.Cpp;
				case 5: return PreviewLanguage.C;
				default: return PreviewLanguage.Unknown;
			}
		}

		private void SelectInputModeCombo(PreviewInputMode mode)
		{
			suppressComboEvents = true;
			try
			{
				switch (mode)
				{
					case PreviewInputMode.PresetThenEof: inputModeCombo.SelectedIndex = 1; break;
					case PreviewInputMode.InteractiveLine: inputModeCombo.SelectedIndex = 2; break;
					default: inputModeCombo.SelectedIndex = 0; break;
				}
			}
			finally
			{
				suppressComboEvents = false;
			}
		}

		private PreviewInputMode GetSelectedInputMode()
		{
			if (inputModeCombo == null) return PreviewInputMode.None;
			switch (inputModeCombo.SelectedIndex)
			{
				case 1: return PreviewInputMode.PresetThenEof;
				case 2: return PreviewInputMode.InteractiveLine;
				default: return PreviewInputMode.None;
			}
		}

		private Button MakeAutoBtn(string text, int height, Font font, Color bg, Color fg, EventHandler onClick)
		{
			Size sz = TextRenderer.MeasureText(text, font);
			int w = Math.Max(S(64), sz.Width + S(20));
			Button b = new Button
			{
				Text = text,
				Width = w,
				Height = height,
				FlatStyle = FlatStyle.Flat,
				BackColor = bg,
				ForeColor = fg,
				Cursor = Cursors.Hand,
				Font = font,
				AutoSize = false
			};
			b.FlatAppearance.BorderColor = (bg == Color.White) ? Color.FromArgb(203, 213, 225) : bg;
			b.Click += onClick;
			return b;
		}

		private void SetStatusText(string text)
		{
			if (!IsDisposed && statusLabel != null)
			{
				statusLabel.Text = text ?? "";
			}
		}

		private void OnConsoleKeyDown(object sender, KeyEventArgs e)
		{
			if (consoleBox == null || consoleBox.ReadOnly || !isRunning || isStopping)
			{
				return;
			}
			if (GetSelectedInputMode() != PreviewInputMode.InteractiveLine)
			{
				return;
			}
			// 允许在任意位置 Ctrl+C 复制
			if (e.Control && e.KeyCode == Keys.C)
			{
				return;
			}
			// Ctrl+D 发送输入结束信号 EOF
			if (e.Control && e.KeyCode == Keys.D)
			{
				e.SuppressKeyPress = true;
				OnSendEofClicked();
				return;
			}
			if (e.KeyCode == Keys.Home)
			{
				e.SuppressKeyPress = true;
				consoleBox.SelectionStart = Math.Min(consoleInputStartIndex, consoleBox.TextLength);
				consoleBox.SelectionLength = 0;
				return;
			}
			if (e.KeyCode == Keys.Back)
			{
				if (consoleBox.SelectionStart <= consoleInputStartIndex && consoleBox.SelectionLength == 0)
				{
					e.SuppressKeyPress = true;
					return;
				}
				if (consoleBox.SelectionStart < consoleInputStartIndex)
				{
					e.SuppressKeyPress = true;
					return;
				}
			}
			if (e.KeyCode == Keys.Delete && consoleBox.SelectionStart < consoleInputStartIndex)
			{
				e.SuppressKeyPress = true;
				return;
			}
			if (e.KeyCode == Keys.Left && consoleBox.SelectionStart <= consoleInputStartIndex && consoleBox.SelectionLength == 0)
			{
				e.SuppressKeyPress = true;
				return;
			}
			if (e.KeyCode == Keys.Enter)
			{
				if (consoleBox.IsImeComposing) return;
				e.SuppressKeyPress = true;
				int start = Math.Max(0, Math.Min(consoleInputStartIndex, consoleBox.TextLength));
				string typed = consoleBox.Text.Substring(start).Replace("\r", "").Replace("\n", "");
				consoleBox.SelectionStart = consoleBox.TextLength;
				consoleBox.SelectionLength = 0;
				consoleBox.AppendText("\r\n");
				consoleInputStartIndex = consoleBox.TextLength;
				consoleBox.ScrollToCaret();

				if (runner.IsInputStreamOpen)
				{
					if (!runner.SendInputLine(typed))
					{
						SetStatusText("输入发送失败（程序可能已退出或关闭输入）");
					}
				}
				return;
			}
		}

		private void OnConsoleKeyPress(object sender, KeyPressEventArgs e)
		{
			if (consoleBox == null || consoleBox.ReadOnly || !isRunning || isStopping)
			{
				return;
			}
			if (char.IsControl(e.KeyChar))
			{
				return;
			}
			if (consoleBox.SelectionStart < consoleInputStartIndex)
			{
				consoleBox.SelectionStart = consoleBox.TextLength;
				consoleBox.SelectionLength = 0;
			}
			consoleBox.SelectionColor = Color.FromArgb(96, 211, 148);
		}

		private void SubmitInteractiveStdin()
		{
			// A: 未运行时不得仅凭回车隐式启动程序
			if (!isRunning || isStopping || GetSelectedInputMode() != PreviewInputMode.InteractiveLine)
			{
				return;
			}
			string line = stdinBox.Text ?? "";
			if (!runner.IsInputStreamOpen)
			{
				SetStatusText("当前程序输入通道未开放或已结束");
				return;
			}
			if (runner.SendInputLine(line))
			{
				EnqueueConsoleChunk(activeRunId, line + "\r\n", false, Color.FromArgb(96, 211, 148));
				stdinBox.Clear();
				stdinBox.Focus();
			}
			else
			{
				SetStatusText("输入发送失败（程序可能已退出或关闭输入），已保留输入框内容");
			}
		}

		private void OnSendEofClicked()
		{
			if (!isRunning || isStopping) return;
			if (runner.CloseInputStream())
			{
				EnqueueConsoleChunk(activeRunId, "[已发送输入结束信号 EOF]\r\n", false, Color.FromArgb(148, 163, 184));
				sendStdinButton.Enabled = false;
				eofStdinButton.Enabled = false;
				SetStatusText("已发送 EOF，等待程序结束...");
			}
		}

		private void CancelActiveRun()
		{
			if (isStopping) return;
			if (isRunning)
			{
				isStopping = true;
				stopButton.Enabled = false;
				stopButton.Text = "正在停止...";
				sendStdinButton.Enabled = false;
				eofStdinButton.Enabled = false;
				SetStatusText("正在停止当前运行并回收进程...");
			}

			if (webBrowser != null && webBrowser.Visible)
			{
				try { webBrowser.Stop(); } catch { }
			}

			CancellationTokenSource cts = runCts;
			if (cts != null)
			{
				try { cts.Cancel(); } catch { }
			}
			runner.StopCurrentProcess();
		}

		private void ReleaseRunSlotIfHeld()
		{
			long slotId = heldSlotRunId;
			if (slotId > 0)
			{
				heldSlotRunId = 0;
				if (releaseRunSlot != null)
				{
					try { releaseRunSlot(slotId); } catch { }
				}
			}
		}

		private async Task RunPreviewAsync()
		{
			if (isRunning || isStopping) return;

			PreviewLanguage lang = GetSelectedLanguage();
			string currentCode = codeEditor.Text ?? "";
			PreviewRenderKind kind = CodePreviewRunner.DetectRenderKind(lang, currentCode);
			PreviewInputMode inputMode = GetSelectedInputMode();
			PreviewCapability cap = runner.ProbeCapability(lang, kind);

			if (!CodePreviewRunner.CanStartPreview(policyAllowsRun, true, cap.CanRun, isRunning))
			{
				RefreshCapabilityUi();
				return;
			}

			// 风险提示绑定到当前确切代码与模式快照
			string snapshotKey = lang.ToString() + "|" + inputMode.ToString() + "|" + currentCode;
			List<string> risks = CodePreviewRunner.FindRiskyPatterns(currentCode);
			if (risks.Count > 0 && !string.Equals(authorizedRiskSnapshotKey, snapshotKey, StringComparison.Ordinal))
			{
				DialogResult dr = MessageBox.Show(
					this,
					"检测到待运行代码包含以下风险操作：\r\n\r\n- " + string.Join("\r\n- ", risks.ToArray()) +
					"\r\n\r\n注意：代码将以本机当前用户权限在临时工作目录中运行。\r\n是否确认运行本次代码快照？",
					"代码运行风险确认",
					MessageBoxButtons.YesNo,
					MessageBoxIcon.Warning);
				if (dr != DialogResult.Yes)
				{
					SetStatusText("已取消运行（未确认风险操作）");
					return;
				}
				authorizedRiskSnapshotKey = snapshotKey;
			}

			long runId = CodePreviewRunner.AllocateRunId();
			if (tryAcquireRunSlot != null && !tryAcquireRunSlot(runId))
			{
				SetStatusText("已有其他预览程序正在运行，请先停止后再试");
				return;
			}
			heldSlotRunId = runId;
			activeRunId = runId;
			RunInvocationCountForTest++;

			runCts = new CancellationTokenSource();
			CancellationToken token = runCts.Token;

			isRunning = true;
			isStopping = false;
			runButton.Enabled = false;
			langCombo.Enabled = false;
			inputModeCombo.Enabled = false;
			stopButton.Text = "■ 停止";
			stopButton.Enabled = true;
			fixWithAiButton.Enabled = false;

			lock (consoleQueueLock)
			{
				consoleQueue.Clear();
				queuedConsoleChars = 0;
				firstChunkFlushedForRun = false;
			}
			consoleBox.Clear();
			consoleInputStartIndex = 0;
			consoleBox.ReadOnly = !(inputMode == PreviewInputMode.InteractiveLine && lang != PreviewLanguage.Html);
			DisposeCurrentBitmap();
			previewImages.Clear();
			imageErrorLabel.Visible = false;
			expectedHtmlUri = null;
			expectedWebRunId = 0;
			webBrowser.Visible = false;
			imagePanel.Visible = false;
			if (isNarrowLayout)
			{
				narrowTabs.SelectedTab = narrowOutputPage;
			}
			if (kind != PreviewRenderKind.Web)
			{
				outputTabs.SelectedTab = consoleTab;
			}

			string initialStdin = (inputMode == PreviewInputMode.None) ? "" : (stdinBox.Text ?? "");
			if (inputMode == PreviewInputMode.InteractiveLine && !string.IsNullOrEmpty(initialStdin))
			{
				stdinBox.Clear();
			}

			SetStatusText(lang == PreviewLanguage.Html ? "正在生成网页预览..." : ("正在运行 (" + cap.ToolSource + ")..."));
			UpdateInputPanelVisibility();

			CodePreviewRequest req = new CodePreviewRequest
			{
				RunId = runId,
				RawLanguage = rawLanguage,
				ExplicitLanguage = lang,
				Code = currentCode,
				InputMode = inputMode,
				InputModeExplicit = true,
				StdinText = initialStdin,
				ConsoleTimeoutMs = 15000,
				CompileTimeoutMs = 20000,
				InteractiveTimeoutMs = 300000,
				PolicyAllowsRun = policyAllowsRun,
				UserRequestedRun = true
			};

			try
			{
				// 交互模式下直接聚焦黑色控制台，支持直接敲字回车输入
				if (inputMode == PreviewInputMode.InteractiveLine && lang != PreviewLanguage.Html)
				{
					consoleBox.ReadOnly = false;
					consoleBox.Focus();
					consoleBox.SelectionStart = consoleBox.TextLength;
				}

				CodePreviewResult res = await runner.RunAsync(req, delegate(string chunk, bool isErr)
				{
					EnqueueConsoleChunk(runId, chunk, isErr, Color.Empty);
				}, token);

				if (IsDisposed || activeRunId != runId) return;
				FlushConsoleQueue();
				lastResult = res;

				if (res.RenderKind == PreviewRenderKind.Web && res.Success && !string.IsNullOrEmpty(res.HtmlFilePath) && File.Exists(res.HtmlFilePath))
				{
					string fileUri = new Uri(res.HtmlFilePath).AbsoluteUri;
					expectedHtmlUri = fileUri;
					expectedWebRunId = runId;
					webBrowser.Visible = true;
					imagePanel.Visible = false;
					WebNavigationCountForTest++;
					webBrowser.Navigate(fileUri);
					outputTabs.SelectedTab = visualTab;
					EnqueueConsoleChunk(runId, "已生成预览文件，正在载入网页控件：" + res.HtmlFilePath + "\r\n", false, Color.Empty);
					FlushConsoleQueue();
				}
				else if (res.ImagePaths != null && res.ImagePaths.Count > 0)
				{
					previewImages = new List<string>(res.ImagePaths);
					webBrowser.Visible = false;
					imagePanel.Visible = true;
					imageNavBar.Visible = (previewImages.Count > 1);
					ShowPreviewImage(0);
					outputTabs.SelectedTab = visualTab;
					string imgMsg = string.Format("\r\n[已捕获 {0} 张图表，请在“图形 / 网页预览”页查看]", previewImages.Count);
					if (res.SkippedImageCount > 0)
					{
						imgMsg += string.Format("（另跳过 {0} 张：{1}）", res.SkippedImageCount, res.ImageSkipReason ?? "超出限额");
					}
					EnqueueConsoleChunk(runId, imgMsg + "\r\n", false, Color.Empty);
					FlushConsoleQueue();
				}
				else if (string.IsNullOrWhiteSpace(consoleBox.Text))
				{
					if (!string.IsNullOrWhiteSpace(res.Stdout)) EnqueueConsoleChunk(runId, res.Stdout, false, Color.Empty);
					if (!string.IsNullOrWhiteSpace(res.Stderr)) EnqueueConsoleChunk(runId, res.Stderr, true, Color.Empty);
					FlushConsoleQueue();
					if (string.IsNullOrWhiteSpace(consoleBox.Text))
					{
						AppendConsoleText(res.Success ? "(程序已正常退出，无控制台输出)\r\n" : (res.Summary + "\r\n"), !res.Success, Color.Empty);
					}
				}

				string timing = (res.CompileElapsedMs > 0)
					? string.Format("编译 {0} ms / 总计 {1} ms", res.CompileElapsedMs, res.ElapsedMs)
					: string.Format("{0} ms", res.ElapsedMs);
				SetStatusText(string.Format("{0} · {1}", res.Summary, timing));

				// D + v4.5: 报错时提供“请 AI 分析”，运行成功时提供“让 AI 调整”（可填一句话修改画面/逻辑）
				lastRunCodeSnapshot = currentCode;
				bool isFixableError = (res.EndReason == PreviewEndReason.CompileError || res.EndReason == PreviewEndReason.RuntimeError);
				bool canAskAi = (isFixableError || res.Success) && onRequestAiFix != null;
				if (isFixableError)
				{
					failedCodeSnapshot = currentCode;
					failedRunId = runId;
					codeModifiedAfterFail = false;
					fixWithAiButton.Text = "请 AI 分析";
				}
				else if (res.Success)
				{
					failedRunId = runId;
					fixWithAiButton.Text = "让 AI 调整";
				}
				fixWithAiButton.Enabled = canAskAi;
				LayoutTopBar();
			}
			catch (OperationCanceledException)
			{
				if (!IsDisposed && activeRunId == runId)
				{
					FlushConsoleQueue();
					SetStatusText("已手动停止运行");
					AppendConsoleText("\r\n[已手动停止运行]\r\n", true, Color.Empty);
				}
			}
			catch (Exception ex)
			{
				if (!IsDisposed && activeRunId == runId)
				{
					FlushConsoleQueue();
					SetStatusText("运行异常：" + ex.Message);
					AppendConsoleText("\r\n[异常] " + ex.Message + "\r\n", true, Color.Empty);
				}
			}
			finally
			{
				ReleaseRunSlotIfHeld();
				isRunning = false;
				isStopping = false;
				if (!IsDisposed)
				{
					stopButton.Text = "■ 停止";
					stopButton.Enabled = false;
					consoleBox.ReadOnly = true;
					langCombo.Enabled = true;
					inputModeCombo.Enabled = true;
					sendStdinButton.Enabled = false;
					eofStdinButton.Enabled = false;
					runButton.Enabled = policyAllowsRun && runner.ProbeCapability(GetSelectedLanguage(), CodePreviewRunner.DetectRenderKind(GetSelectedLanguage(), codeEditor.Text)).CanRun;
				}
			}
		}

		private void EnqueueConsoleChunk(long runId, string text, bool isError, Color overrideColor)
		{
			if (IsDisposed || string.IsNullOrEmpty(text)) return;
			bool triggerImmediate = false;
			lock (consoleQueueLock)
			{
				if (runId != activeRunId) return;
				if (queuedConsoleChars >= MaxPendingConsoleChars) return;
				int allow = MaxPendingConsoleChars - queuedConsoleChars;
				string slice = (text.Length > allow) ? text.Substring(0, allow) : text;
				consoleQueue.Enqueue(new ConsoleChunk
				{
					RunId = runId,
					Text = slice,
					IsError = isError,
					OverrideColor = overrideColor
				});
				queuedConsoleChars += slice.Length;
				if (!firstChunkFlushedForRun)
				{
					firstChunkFlushedForRun = true;
					triggerImmediate = true;
				}
			}
			if (triggerImmediate && IsHandleCreated && !IsDisposed)
			{
				try { BeginInvoke(new Action(FlushConsoleQueue)); } catch { }
			}
		}

		private void FlushConsoleQueue()
		{
			if (IsDisposed || consoleBox == null || consoleBox.IsDisposed) return;
			List<ConsoleChunk> batch = null;
			lock (consoleQueueLock)
			{
				if (consoleQueue.Count == 0) return;
				batch = new List<ConsoleChunk>(consoleQueue.Count);
				while (consoleQueue.Count > 0)
				{
					ConsoleChunk c = consoleQueue.Dequeue();
					if (c.RunId == activeRunId)
					{
						batch.Add(c);
					}
				}
				queuedConsoleChars = 0;
			}
			if (batch == null || batch.Count == 0) return;

			bool stickToBottom = IsConsoleNearBottom();
			for (int i = 0; i < batch.Count; i++)
			{
				AppendConsoleTextCore(batch[i].Text, batch[i].IsError, batch[i].OverrideColor, stickToBottom);
			}
		}

		private bool IsConsoleNearBottom()
		{
			if (consoleBox == null || !consoleBox.IsHandleCreated) return true;
			try
			{
				int minPos;
				int maxPos;
				if (!GetScrollRange(consoleBox.Handle, SB_VERT, out minPos, out maxPos)) return true;
				int curPos = GetScrollPos(consoleBox.Handle, SB_VERT);
				int visibleHeight = Math.Max(1, consoleBox.ClientSize.Height);
				return (maxPos <= visibleHeight) || (curPos + visibleHeight + 40 >= maxPos);
			}
			catch
			{
				return true;
			}
		}

		private void AppendConsoleText(string text, bool isError, Color overrideColor)
		{
			bool stick = IsConsoleNearBottom();
			AppendConsoleTextCore(text, isError, overrideColor, stick);
		}

		private void AppendConsoleTextCore(string text, bool isError, Color overrideColor, bool scrollToEnd)
		{
			if (IsDisposed || consoleBox.IsDisposed || string.IsNullOrEmpty(text)) return;
			int oldSelStart = consoleBox.SelectionStart;
			int oldSelLen = consoleBox.SelectionLength;

			consoleBox.SelectionStart = consoleBox.TextLength;
			consoleBox.SelectionLength = 0;
			if (!overrideColor.IsEmpty)
			{
				consoleBox.SelectionColor = overrideColor;
			}
			else
			{
				consoleBox.SelectionColor = isError ? Color.FromArgb(248, 113, 113) : Color.FromArgb(226, 232, 240);
			}
			consoleBox.AppendText(text);
			consoleBox.SelectionColor = consoleBox.ForeColor;
			consoleInputStartIndex = consoleBox.TextLength;
			if (scrollToEnd)
			{
				consoleBox.SelectionStart = consoleBox.TextLength;
				consoleBox.SelectionLength = 0;
				consoleBox.ScrollToCaret();
			}
			else
			{
				consoleBox.SelectionStart = oldSelStart;
				consoleBox.SelectionLength = oldSelLen;
			}
		}

		private void ShowPreviewImage(int idx)
		{
			if (previewImages == null || previewImages.Count == 0) return;
			if (idx < 0) idx = 0;
			if (idx >= previewImages.Count) idx = previewImages.Count - 1;
			currentImageIndex = idx;
			DisposeCurrentBitmap();
			imageErrorLabel.Visible = false;

			try
			{
				string imgPath = previewImages[idx];
				FileInfo fi = new FileInfo(imgPath);
				if (!fi.Exists || fi.Length <= 0)
				{
					throw new InvalidOperationException("图像文件不存在或为空");
				}
				if (fi.Length > 16L * 1024L * 1024L)
				{
					throw new InvalidOperationException("单张图像超过 16 MiB 限制，已跳过加载");
				}
				byte[] bytes = File.ReadAllBytes(imgPath);
				using (MemoryStream ms = new MemoryStream(bytes))
				{
					Image img = Image.FromStream(ms);
					long pixels = (long)img.Width * (long)img.Height;
					if (pixels > MaxDecodedImagePixels)
					{
						img.Dispose();
						throw new InvalidOperationException(string.Format("图像分辨率过高（{0} 像素，上限 800 万像素），已拒绝解码以防低配机内存溢出", pixels));
					}
					currentBitmap = img;
				}
				pictureBox.Image = currentBitmap;
			}
			catch (Exception ex)
			{
				pictureBox.Image = null;
				imageErrorLabel.Text = "图像加载失败：" + ex.Message;
				imageErrorLabel.Visible = true;
			}
			imgIndexLabel.Text = string.Format("{0} / {1}", currentImageIndex + 1, previewImages.Count);
			prevImgBtn.Enabled = (currentImageIndex > 0);
			nextImgBtn.Enabled = (currentImageIndex < previewImages.Count - 1);
		}

		private void DisposeCurrentBitmap()
		{
			if (pictureBox != null) pictureBox.Image = null;
			if (currentBitmap != null)
			{
				try { currentBitmap.Dispose(); } catch { }
				currentBitmap = null;
			}
		}

		private string PromptAdjustmentInstruction()
		{
			using (Form dlg = new Form())
			{
				dlg.Text = "让 AI 调整预览效果";
				dlg.Size = new Size(S(440), S(180));
				dlg.StartPosition = FormStartPosition.CenterParent;
				dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
				dlg.MaximizeBox = false;
				dlg.MinimizeBox = false;
				dlg.Font = new Font("Microsoft YaHei UI", 9f);

				Label tip = new Label
				{
					Text = "请描述希望如何调整当前代码或画面（例如：把笑脸涂成黄色、嘴巴改成微笑弧线）：",
					Location = new Point(S(14), S(14)),
					Width = S(396),
					Height = S(36)
				};
				TextBox tb = new TextBox
				{
					Location = new Point(S(14), S(54)),
					Width = S(396),
					Font = new Font("Microsoft YaHei UI", 9.5f)
				};
				Button ok = new Button
				{
					Text = "提交调整",
					DialogResult = DialogResult.OK,
					Location = new Point(S(240), S(96)),
					Width = S(82),
					Height = S(30)
				};
				Button cancel = new Button
				{
					Text = "取消",
					DialogResult = DialogResult.Cancel,
					Location = new Point(S(328), S(96)),
					Width = S(82),
					Height = S(30)
				};
				dlg.Controls.Add(tip);
				dlg.Controls.Add(tb);
				dlg.Controls.Add(ok);
				dlg.Controls.Add(cancel);
				dlg.AcceptButton = ok;
				dlg.CancelButton = cancel;
				return (dlg.ShowDialog(this) == DialogResult.OK) ? (tb.Text ?? "").Trim() : null;
			}
		}

		private async Task OnFixWithAiClickedAsync()
		{
			if (onRequestAiFix == null || lastResult == null || failedRunId <= 0) return;
			bool isAdjust = lastResult.Success;
			if (!isAdjust && lastResult.EndReason != PreviewEndReason.CompileError && lastResult.EndReason != PreviewEndReason.RuntimeError)
			{
				SetStatusText("仅运行成功或编译/运行报错可提交 AI 处理");
				return;
			}

			string adjustNote = null;
			if (isAdjust)
			{
				adjustNote = PromptAdjustmentInstruction();
				if (string.IsNullOrWhiteSpace(adjustNote))
				{
					return;
				}
			}

			string codeForFix = isAdjust ? (lastRunCodeSnapshot ?? (codeEditor.Text ?? "")) : (failedCodeSnapshot ?? (codeEditor.Text ?? ""));
			string excerpt = isAdjust ? "" : CodePreviewRunner.BuildErrorExcerpt(lastResult.Stderr, lastResult.Summary, 2000);
			PreviewLanguage selectedLang = GetSelectedLanguage();
			PreviewFixRequest req = new PreviewFixRequest
			{
				SourceConversationId = sourceConversationId,
				FailedRunId = failedRunId,
				Language = selectedLang.ToString().ToLowerInvariant(),
				FailedCode = codeForFix,
				ErrorExcerpt = excerpt,
				Summary = lastResult.Summary,
				CodeModifiedAfterFail = !isAdjust && codeModifiedAfterFail,
				IsAdjustment = isAdjust,
				AdjustmentInstruction = adjustNote,
				EnvironmentSummary = CodePreviewRunner.BuildEnvironmentSummary(selectedLang, lastResult.ToolSource),
				DiagnosticHint = isAdjust ? "" : CodePreviewRunner.BuildDeterministicDiagnosticHint(selectedLang, excerpt)
			};

			fixWithAiButton.Enabled = false;
			try
			{
				bool accepted = await onRequestAiFix(req);
				if (!IsDisposed)
				{
					if (accepted)
					{
						SetStatusText("已将本次失败快照提交给本地 AI 分析（建议生效前请复跑验证）");
					}
					else
					{
						SetStatusText("未提交给主窗（可点击下方重试或复制报错信息）");
						fixWithAiButton.Enabled = true;
					}
				}
			}
			catch (Exception ex)
			{
				if (!IsDisposed)
				{
					SetStatusText("提交分析失败：" + ex.Message);
					fixWithAiButton.Enabled = true;
				}
			}
		}
	}
}
