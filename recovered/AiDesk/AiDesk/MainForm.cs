using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AiDesk
{
	internal sealed class MainForm : Form
	{
		private const int WM_HOTKEY = 0x0312;
		private const int HOTKEY_ID_CAPTURE = 0xA1D5;
		private const uint MOD_ALT = 0x0001;
		private const uint VK_Q = 0x51;

		[DllImport("user32.dll", SetLastError = true)]
		private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

		[DllImport("user32.dll", SetLastError = true)]
		private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

		private bool globalHotkeyRegistered;

		private bool capturingScreen;

		protected override void OnHandleCreated(EventArgs e)
		{
			base.OnHandleCreated(e);
			try
			{
				globalHotkeyRegistered = RegisterHotKey(Handle, HOTKEY_ID_CAPTURE, MOD_ALT, VK_Q);
			}
			catch
			{
				globalHotkeyRegistered = false;
			}
		}

		protected override void WndProc(ref Message m)
		{
			if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID_CAPTURE)
			{
				if (!busy && !capturingScreen && !IsDisposed)
				{
					BeginInvoke(new Action(delegate
					{
						if (!busy && !capturingScreen && !IsDisposed)
						{
							CaptureScreenAsync(true);
						}
					}));
				}
				return;
			}
			base.WndProc(ref m);
		}
		private sealed class NoAutoJumpPanel : Panel
		{
			protected override Point ScrollToControl(Control activeControl)
			{
				// 禁止 WinForms 在窗口重新激活或子控件获得焦点时擅自把滚动条拉回顶部
				return DisplayRectangle.Location;
			}
		}

		private sealed class WindowStateConfig
		{
			public int Width { get; set; }
			public int Height { get; set; }
			public int Left { get; set; }
			public int Top { get; set; }
			public bool Maximized { get; set; }
			public float FontSize { get; set; }
		}

		private static Mutex instanceMutex;

		private readonly string root;

		private readonly AppConfig config;

		private readonly LlamaService llama;

		private readonly ChatClient chat;

		private readonly CancellationTokenSource closing = new CancellationTokenSource();

		private readonly List<PendingAttachment> attachments = new List<PendingAttachment>();

		private readonly HashSet<PendingAttachment> edited = new HashSet<PendingAttachment>();

		private readonly System.Windows.Forms.Timer streamTimer = new System.Windows.Forms.Timer
		{
			Interval = 50
		};

		private readonly System.Windows.Forms.Timer resizeDebounceTimer = new System.Windows.Forms.Timer
		{
			Interval = 60
		};

		private readonly object streamLock = new object();

		private readonly StringBuilder streamBuffer = new StringBuilder();

		private string lastRenderedStream = "";

		private int streamAttemptId;

		private bool firstStreamFlushQueued;

		private bool suppressBubbleRelayout;

		private Task startupTask;

		private CancellationTokenSource warmupCancellation;

		private readonly SemaphoreSlim ocrSemaphore = new SemaphoreSlim(1, 1);

		private string conversationSystemPrompt;

		private List<string> lastTurnAttachmentPaths = new List<string>();

		private string lastGeneratedOfficeFile;

		private ChatMessageView streamBubble;

		private readonly string[] templates = new string[9] { "直接提问", "生成/改Office", "编写爬虫", "生成代码", "修复 Bug", "解释代码", "分析报错", "代码审查", "生成小工具" };

		private CancellationTokenSource requestCancellation;

		private readonly Dictionary<PendingAttachment, CancellationTokenSource> ocrTasks = new Dictionary<PendingAttachment, CancellationTokenSource>();

		private long activePreviewRunId;

		private StoredConversation conversation;

		private bool busy;

		private bool loadingSessions;

		private bool autoFollowScroll = true;

		private float chatFontSize = 10.5f;

		private Label titleLabel;

		private Label modelLabel;

		private ComboBox sessionSelector;

		private Button exportButton;

		private Button newChatButton;

		private Button kbButton;

		private Button updateButton;

		private Button undoOfficeButton;

		private KnowledgeBase knowledgeBase;

		private string activeRepoMap;

		private Panel messageHost;

		private Panel messageList;

		private bool relayoutingMessageList;

		private bool programmaticScrolling;

		private Button scrollBottomButton;

		private Button dropButton;

		private TextBox input;

		private Label inputPlaceholder;

		private Button sendButton;

		private Button stopButton;

		private Button regenerateButton;

		private Button previewResultButton;

		private Button previewAttachmentButton;

		private Button captureButton;

		private Button attachButton;

		private Button projectButton;

		private Label statusLabel;

		private Label contextMeterLabel;

		private Panel attachmentBar;

		private Label attachmentCountLabel;

		private ComboBox attachmentList;

		private TextBox attachmentEditor;

		private bool loadingAttachment;

		private ComboBox promptTemplate;

		private Button removeAttachmentButton;

		private Button clearAttachmentsButton;

		private Button retryButton;

		private string lastUserInput;

		private bool canRetry;

		private static readonly Color PageColor = Color.White;

		private static readonly Color HeaderColor = Color.FromArgb(245, 248, 247);

		private static readonly Color BorderColor = Color.FromArgb(206, 218, 215);

		private static readonly Color TextColor = Color.FromArgb(26, 42, 42);

		private static readonly Color MutedColor = Color.FromArgb(82, 101, 100);

		private static readonly Color AccentColor = Color.FromArgb(0, 103, 93);

		internal int AttachmentCount
		{
			get
			{
				return attachments.Count;
			}
		}

		internal string InputText
		{
			get
			{
				return input.Text;
			}
		}

		public MainForm()
		{
			root = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) + Path.DirectorySeparatorChar;
			Environment.CurrentDirectory = root;
			config = AppConfig.Load(root);
			if (!MinerU.Available(root))
			{
				throw new InvalidOperationException("离线识别组件不完整，请保留整个 runtime 目录，不要只复制 AiDesk.exe。");
			}
			string name = "Local\\AiDesk-" + root.Replace('\\', '_').GetHashCode().ToString("X8");
			bool createdNew;
			instanceMutex = new Mutex(true, name, out createdNew);
			if (!createdNew)
			{
				throw new InvalidOperationException("这个离线包已经在运行，请使用已打开的窗口。");
			}
			llama = new LlamaService(root, config);
			chat = new ChatClient(llama.Port, config.MaxTokens, llama.ApiKey);
			knowledgeBase = new KnowledgeBase(root);
			AllowDrop = true;
			DragEnter += OnDragEnter;
			DragDrop += OnDragDrop;

			base.Shown += delegate
			{
				// 首帧渲染后强制定位到最新对话底部，并保持跟随最新消息
				BeginInvoke(new Action(delegate
				{
					if (!IsDisposed)
					{
						LayoutTranscript();
						autoFollowScroll = true;
						ScrollToBottom();
					}
				}));
				Task unusedScrollGuard = Task.Delay(180).ContinueWith(delegate
				{
					if (!IsDisposed && IsHandleCreated)
					{
						try
						{
							BeginInvoke(new Action(delegate
							{
								if (!IsDisposed && autoFollowScroll)
								{
									RelayoutMessageList();
									ScrollToBottom();
								}
							}));
						}
						catch
						{
						}
					}
				}, TaskScheduler.Default);
				Task unused = Task.Run(delegate { ConversationStore.CleanupTempFiles(root, 7); });
				// 01 启动即用：后台静默预载模型，不锁定输入框，用户打开软件即可立即输入并秒答本地确定性问题
				startupTask = StartModelInBackgroundAsync(closing.Token);
			};
			using (Graphics g = CreateGraphics())
			{
				dpiScale = Math.Max(1f, g.DpiX / 96f);
			}
			Text = config.PackageName;
			base.StartPosition = FormStartPosition.CenterScreen;
			MinimumSize = new Size(S(820), S(540));
			base.ClientSize = new Size(S(1020), S(700));
			BackColor = PageColor;
			Font = new Font("Microsoft YaHei UI", 9f);
			streamTimer.Tick += delegate
			{
				FlushStreamToBubble(streamAttemptId, streamBubble);
			};
			BuildLayout();
			UpdateKbButtonLabel();
			RestoreWindowState();
			base.FormClosing += OnFormClosing;
			// 06 历史记录加速：启动仅扫描并读取一次会话列表，供 Load 与下拉框共享
			LoadConversation("code");
			UpdateSendState();
			UpdateContextMeter();
		}

		internal static bool CanStartPrewarm(bool isClosing, bool foregroundBusy, bool hasPendingAttachments, bool skipByProfile)
		{
			return !isClosing && !foregroundBusy && !hasPendingAttachments && !skipByProfile;
		}

		private void CancelWarmup()
		{
			CancellationTokenSource cts = warmupCancellation;
			if (cts != null)
			{
				try { cts.Cancel(); } catch { }
			}
		}

		private async Task StartModelInBackgroundAsync(CancellationToken closingToken)
		{
			if (!busy)
			{
				SetStatus("正在后台加载 " + config.CodeModelName + "（已可直接输入或本地计算）...");
			}
			try
			{
				await llama.EnsureRunningAsync("code", closingToken);
				if (IsDisposed || closingToken.IsCancellationRequested)
				{
					return;
				}
				ComputeProfile activeProfile = llama.ActiveProfile;
				if (activeProfile != null)
				{
					streamTimer.Interval = Math.Max(50, activeProfile.StreamIntervalMs);
				}
				RefreshModelBadge();
				UpdateContextMeter();
				if (!busy)
				{
					SetStatus("就绪 · " + llama.ActiveBackend);
					Task unusedWarmup = ScheduleIdleWarmupAsync(activeProfile);
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception ex)
			{
				if (!IsDisposed && !closingToken.IsCancellationRequested && !busy)
				{
					SetStatus("模型加载失败：" + ex.Message + "（本地计算仍可用）");
				}
			}
		}

		private async Task ScheduleIdleWarmupAsync(ComputeProfile activeProfile)
		{
			CancelWarmup();
			CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
			warmupCancellation = cts;
			try
			{
				await Task.Delay(2000, cts.Token);
				if (IsDisposed || !CanStartPrewarm(cts.Token.IsCancellationRequested, busy, attachments.Count > 0 || ocrTasks.Count > 0, false))
				{
					return;
				}
				await llama.WarmupPromptCacheAsync(PromptComposer.FixedBaseSystemInstruction(), cts.Token);
				bool skipOcr = activeProfile != null && activeProfile.SkipStartupOcrPrewarm;
				if (IsDisposed || !CanStartPrewarm(cts.Token.IsCancellationRequested, busy, attachments.Count > 0 || ocrTasks.Count > 0, skipOcr))
				{
					return;
				}
				await MinerU.PrewarmOcrServerAsync(root, cts.Token);
			}
			catch (OperationCanceledException)
			{
			}
			catch
			{
			}
			finally
			{
				if (warmupCancellation == cts)
				{
					warmupCancellation = null;
				}
				cts.Dispose();
			}
		}

		private void BeginStreamAttempt()
		{
			lock (streamLock)
			{
				streamAttemptId++;
				streamBuffer.Clear();
				firstStreamFlushQueued = false;
			}
			lastRenderedStream = "";
		}

		private void AppendStreamText(int attempt, ChatMessageView target, string delta)
		{
			if (string.IsNullOrEmpty(delta))
			{
				return;
			}
			bool shouldQueueFirstFlush = false;
			lock (streamLock)
			{
				if (attempt != streamAttemptId)
				{
					return;
				}
				streamBuffer.Append(delta);
				if (!firstStreamFlushQueued)
				{
					string current = streamBuffer.ToString();
					// 仅当包含可显示正文且不是未闭合动作标签开头时，触发一次零等待首字立即上屏
					if (!string.IsNullOrWhiteSpace(current) && !current.TrimStart().StartsWith("<", StringComparison.Ordinal))
					{
						string clean = ChatMessageView.SanitizeDisplayText(current, true);
						if (!string.IsNullOrWhiteSpace(clean))
						{
							firstStreamFlushQueued = true;
							shouldQueueFirstFlush = true;
						}
					}
				}
			}
			if (shouldQueueFirstFlush && !IsDisposed && IsHandleCreated)
			{
				try
				{
					BeginInvoke(new Action(delegate
					{
						FlushStreamToBubble(attempt, target);
					}));
				}
				catch
				{
				}
			}
		}

		private void FlushStreamToBubble(int attempt, ChatMessageView target)
		{
			if (IsDisposed || target == null || target.IsDisposed || target != streamBubble)
			{
				return;
			}
			string snapshot;
			lock (streamLock)
			{
				if (attempt != streamAttemptId)
				{
					return;
				}
				snapshot = streamBuffer.ToString();
			}
			if (!string.Equals(snapshot, lastRenderedStream, StringComparison.Ordinal))
			{
				lastRenderedStream = snapshot;
				int prevHeight = target.Height;
				target.SetStreamingText(snapshot);
				if (target.Height == prevHeight && autoFollowScroll)
				{
					ScrollToBottom();
				}
			}
		}

		private float dpiScale = 1f;

		private int S(int px)
		{
			return (int)Math.Round(px * dpiScale);
		}

		private void BuildLayout()
		{
			Panel header = new Panel
			{
				Dock = DockStyle.Top,
				Height = S(60),
				BackColor = HeaderColor
			};
			header.Paint += delegate(object s, PaintEventArgs e)
			{
				using (Pen pen = new Pen(BorderColor))
				{
					e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
				}
			};
			titleLabel = new Label
			{
				Text = "AiDesk",
				AutoSize = true,
				Font = new Font("Segoe UI", 15f, FontStyle.Bold),
				ForeColor = TextColor
			};
			modelLabel = new Label
			{
				AutoEllipsis = true,
				TextAlign = ContentAlignment.MiddleLeft,
				ForeColor = MutedColor,
				Text = config.CodeModelName + " · v" + Updater.CurrentVersion
			};
			sessionSelector = new ComboBox
			{
				DropDownWidth = S(320),
				DropDownStyle = ComboBoxStyle.DropDownList,
				AccessibleName = "历史会话"
			};
			sessionSelector.SelectedIndexChanged += OnSessionSelected;
			Button searchButton = MakeFlatButton("搜历史", 68, delegate { OpenHistorySearchDialog(); });
			searchButton.AccessibleName = "搜索历史对话 Ctrl+F";
			kbButton = MakeFlatButton("知识库", 100, OnKnowledgeBaseMenu);
			updateButton = MakeFlatButton("更新", 64, OnCheckUpdate);
			exportButton = MakeFlatButton("导出", 58, OnExportMarkdown);
			newChatButton = MakeFlatButton("新对话", 80, OnNewChat);
			newChatButton.ForeColor = AccentColor;
			newChatButton.FlatAppearance.BorderSize = 1;
			newChatButton.FlatAppearance.BorderColor = AccentColor;
			header.Controls.Add(titleLabel);
			header.Controls.Add(modelLabel);
			header.Controls.Add(sessionSelector);
			header.Controls.Add(searchButton);
			header.Controls.Add(kbButton);
			header.Controls.Add(exportButton);
			header.Controls.Add(updateButton);
			header.Controls.Add(newChatButton);
			Action layoutHeader = delegate
			{
				titleLabel.Left = S(20);
				int right = header.ClientSize.Width - S(20);
				foreach (Button action in new[] { newChatButton, updateButton, exportButton, kbButton, searchButton })
				{
					action.Left = right - action.Width;
					right = action.Left - S(4);
				}
				int start = titleLabel.Right + S(12);
				sessionSelector.Width = Math.Max(S(120), Math.Min(S(280), right - start - S(152)));
				sessionSelector.Left = right - sessionSelector.Width - S(4);
				modelLabel.SetBounds(start, 0, Math.Max(0, sessionSelector.Left - start - S(8)), header.Height);
				modelLabel.Visible = modelLabel.Width >= S(80);
				foreach (Control ctrl in header.Controls)
				{
					ctrl.Top = (header.Height - ctrl.Height) / 2;
				}
			};
			UpdateKbButtonLabel();
			header.Resize += delegate { layoutHeader(); };
			header.HandleCreated += delegate { layoutHeader(); };

			Panel footer = new Panel
			{
				Dock = DockStyle.Bottom,
				Height = S(152),
				BackColor = HeaderColor,
				Padding = new Padding(S(20), S(10), S(20), S(6))
			};
			footer.Paint += delegate(object s, PaintEventArgs e)
			{
				using (Pen pen = new Pen(BorderColor))
				{
					e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
				}
			};
			attachmentBar = new Panel
			{
				Dock = DockStyle.Top,
				Height = S(136),
				BackColor = HeaderColor,
				Padding = new Padding(0, 0, 0, S(6)),
				Visible = false
			};
			Panel attachTopRow = new Panel
			{
				Dock = DockStyle.Top,
				Height = S(32)
			};
			attachmentCountLabel = new Label
			{
				Dock = DockStyle.Left,
				AutoSize = false,
				Width = S(78),
				Text = "待发 0 项",
				TextAlign = ContentAlignment.MiddleCenter,
				Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
				ForeColor = AccentColor,
				BackColor = Color.FromArgb(222, 240, 235),
				Margin = new Padding(0, 0, S(6), 0)
			};
			attachmentList = new ComboBox
			{
				Dock = DockStyle.Fill,
				DropDownStyle = ComboBoxStyle.DropDownList,
				Height = S(28),
				AccessibleName = "待发送附件"
			};
			attachmentList.SelectedIndexChanged += delegate
			{
				ShowSelectedAttachment();
			};
			previewAttachmentButton = MakeFlatButton("预览附件", 84, OnPreviewAttachment);
			previewAttachmentButton.Dock = DockStyle.Right;
			removeAttachmentButton = MakeFlatButton("移除", 56, OnRemoveAttachment);
			removeAttachmentButton.Dock = DockStyle.Right;
			clearAttachmentsButton = MakeFlatButton("清空", 56, OnClearAttachments);
			clearAttachmentsButton.Dock = DockStyle.Right;
			attachTopRow.Controls.Add(attachmentList);
			attachTopRow.Controls.Add(attachmentCountLabel);
			attachTopRow.Controls.Add(previewAttachmentButton);
			attachTopRow.Controls.Add(removeAttachmentButton);
			attachTopRow.Controls.Add(clearAttachmentsButton);
			attachmentEditor = new TextBox
			{
				Dock = DockStyle.Fill,
				Multiline = true,
				ScrollBars = ScrollBars.Vertical,
				BorderStyle = BorderStyle.FixedSingle,
				Font = new Font("Consolas", 9f),
				AccessibleName = "图片识别文字或代码内容"
			};
			attachmentEditor.TextChanged += delegate
			{
				PendingAttachment pendingAttachment = SelectedAttachment();
				if (!loadingAttachment && pendingAttachment != null && attachmentEditor.Focused)
				{
					pendingAttachment.SetText(attachmentEditor.Text);
					edited.Add(pendingAttachment);
					UpdateSendState();
					UpdateContextMeter();
				}
			};
			attachmentBar.Controls.Add(attachmentEditor);
			attachmentBar.Controls.Add(attachTopRow);

			captureButton = MakeFlatButton("截图", 56, OnCaptureScreen);
			captureButton.AccessibleName = "截图 Alt+Q";
			attachButton = MakeFlatButton("添加文件", 76, OnAttach);
			attachButton.EnabledChanged += delegate
			{
				if (dropButton != null && !dropButton.IsDisposed)
				{
					dropButton.Enabled = attachButton.Enabled;
				}
			};
			projectButton = MakeFlatButton("添加项目", 76, OnProject);
			undoOfficeButton = MakeFlatButton("撤销修改", 76, OnUndoOffice);
			previewResultButton = MakeFlatButton("预览结果", 76, OnPreviewGenerated);
			regenerateButton = MakeFlatButton("重答", 54, OnRegenerate);
			stopButton = MakeFlatButton("停止", 80, OnStop);
			stopButton.ForeColor = Color.FromArgb(160, 53, 41);
			stopButton.BackColor = Color.FromArgb(255, 237, 232);
			sendButton = MakeFlatButton("发送", 80, OnSend);
			sendButton.BackColor = AccentColor;
			sendButton.ForeColor = Color.White;
			sendButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(0, 88, 79);
			sendButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(0, 71, 64);
			stopButton.EnabledChanged += delegate { sendButton.Visible = !stopButton.Enabled; };
			foreach (Button action in new[] { undoOfficeButton, previewResultButton, regenerateButton, stopButton })
			{
				action.EnabledChanged += delegate { action.Visible = action.Enabled; };
				action.Enabled = false;
			}
			retryButton = MakeFlatButton("重试", 54, OnRetry);
			retryButton.Visible = false;

			promptTemplate = new ComboBox
			{
				Width = S(116),
				Margin = new Padding(0, S(5), 0, 0),
				DropDownStyle = ComboBoxStyle.DropDownList,
				AccessibleName = "提问模板"
			};
			promptTemplate.Items.AddRange(templates);
			promptTemplate.SelectedIndex = 0;
			promptTemplate.SelectedIndexChanged += OnTemplate;

			// 空列吸收剩余宽度，发送和停止始终位于同一个位置。
			Control[] tools = { captureButton, attachButton, projectButton, promptTemplate, null,
				undoOfficeButton, previewResultButton, regenerateButton, retryButton, stopButton, sendButton };
			TableLayoutPanel toolbar = new TableLayoutPanel
			{
				Dock = DockStyle.Bottom,
				Height = S(42),
				ColumnCount = tools.Length,
				Padding = new Padding(0, S(6), 0, 0)
			};
			for (int i = 0; i < tools.Length; i++)
			{
				toolbar.ColumnStyles.Add(tools[i] == null ? new ColumnStyle(SizeType.Percent, 100f) : new ColumnStyle(SizeType.AutoSize));
				if (tools[i] != null) toolbar.Controls.Add(tools[i], i, 0);
			}

			Panel statusPanel = new Panel
			{
				Dock = DockStyle.Bottom,
				Height = S(26)
			};
			statusLabel = new Label
			{
				AutoSize = false,
				Dock = DockStyle.Fill,
				TextAlign = ContentAlignment.MiddleLeft,
				AutoEllipsis = true,
				Font = new Font("Microsoft YaHei UI", 8.5f),
				ForeColor = MutedColor,
				Text = "就绪"
			};
			contextMeterLabel = new Label
			{
				AutoSize = false,
				Dock = DockStyle.Right,
				Width = S(210),
				TextAlign = ContentAlignment.MiddleRight,
				Font = new Font("Microsoft YaHei UI", 8.5f),
				ForeColor = MutedColor,
				Text = "字数 0 / 32000"
			};
			statusPanel.Controls.Add(statusLabel);
			statusPanel.Controls.Add(contextMeterLabel);

			Panel inputBorder = new Panel
			{
				Dock = DockStyle.Fill,
				Padding = new Padding(1),
				BackColor = PageColor
			};
			inputBorder.Paint += delegate(object s, PaintEventArgs e)
			{
				ControlPaint.DrawBorder(e.Graphics, inputBorder.ClientRectangle, input.Focused ? AccentColor : BorderColor, ButtonBorderStyle.Solid);
			};
			Panel inputInner = new Panel
			{
				Dock = DockStyle.Fill,
				Padding = new Padding(S(12), S(8), S(12), S(8)),
				BackColor = PageColor
			};
			input = new TextBox
			{
				Dock = DockStyle.Fill,
				Multiline = true,
				AcceptsReturn = true,
				ScrollBars = ScrollBars.Vertical,
				BorderStyle = BorderStyle.None,
				Font = new Font("Microsoft YaHei UI", 10.5f),
				BackColor = PageColor,
				ForeColor = TextColor,
				AccessibleName = "聊天输入"
			};
			inputPlaceholder = new Label
			{
				Text = "输入问题或粘贴截图",
				AutoSize = false,
				Dock = DockStyle.Fill,
				Font = new Font("Microsoft YaHei UI", 9.5f),
				ForeColor = MutedColor,
				BackColor = PageColor,
				Cursor = Cursors.IBeam
			};
			inputPlaceholder.Click += delegate
			{
				input.Focus();
			};
			input.KeyDown += OnInputKeyDown;
			input.GotFocus += delegate { inputPlaceholder.Hide(); inputBorder.Invalidate(); };
			input.LostFocus += delegate { inputPlaceholder.Visible = input.TextLength == 0; inputBorder.Invalidate(); };
			input.TextChanged += delegate
			{
				inputPlaceholder.Visible = !input.Focused && input.TextLength == 0;
				UpdateSendState();
				UpdateContextMeter();
			};
			inputInner.Controls.Add(input);
			inputInner.Controls.Add(inputPlaceholder);
			inputPlaceholder.BringToFront();
			inputBorder.Controls.Add(inputInner);

			Panel middlePanel = new Panel
			{
				Dock = DockStyle.Fill,
				Padding = new Padding(0, 4, 0, 0)
			};
			middlePanel.Controls.Add(inputBorder);

			footer.Controls.Add(middlePanel);
			footer.Controls.Add(toolbar);
			footer.Controls.Add(statusPanel);
			footer.Controls.Add(attachmentBar);
			footer.Resize += delegate
			{
				UpdateFooterHeight();
			};

			messageHost = new NoAutoJumpPanel
			{
				Dock = DockStyle.Fill,
				AutoScroll = true,
				BackColor = PageColor,
				Padding = new Padding(S(20), S(12), S(20), S(12))
			};
			messageList = new Panel
			{
				Dock = DockStyle.None,
				AutoSize = false,
				Location = new Point(messageHost.Padding.Left, messageHost.Padding.Top),
				Width = 600,
				Height = 1,
				BackColor = PageColor,
				Margin = new Padding(0),
				Padding = new Padding(0)
			};
			messageHost.Controls.Add(messageList);
			messageHost.Scroll += delegate
			{
				UpdateScrollFollowState();
			};
			messageHost.MouseWheel += OnMessageHostMouseWheel;
			resizeDebounceTimer.Tick += delegate
			{
				resizeDebounceTimer.Stop();
				if (!IsDisposed)
				{
					LayoutTranscript();
					PositionScrollButton();
				}
			};
			messageHost.Resize += delegate
			{
				PositionScrollButton();
				resizeDebounceTimer.Stop();
				resizeDebounceTimer.Start();
			};

			scrollBottomButton = new Button
			{
				Text = "回到底部",
				Width = S(104),
				Height = S(32),
				FlatStyle = FlatStyle.Flat,
				BackColor = Color.White,
				ForeColor = AccentColor,
				Font = new Font("Microsoft YaHei UI", 8.5f),
				Visible = false,
				Cursor = Cursors.Hand
			};
			scrollBottomButton.FlatAppearance.BorderColor = BorderColor;
			scrollBottomButton.Click += delegate
			{
				autoFollowScroll = true;
				ScrollToBottom();
				scrollBottomButton.Visible = false;
			};

			base.Controls.Add(messageHost);
			base.Controls.Add(scrollBottomButton);
			scrollBottomButton.BringToFront();
			base.Controls.Add(footer);
			base.Controls.Add(header);
			EnableFileDropRecursive(this);
		}

		private void EnableFileDropRecursive(Control ctrl)
		{
			if (ctrl == null)
			{
				return;
			}
			try
			{
				ctrl.AllowDrop = true;
				ctrl.DragEnter -= OnDragEnter;
				ctrl.DragEnter += OnDragEnter;
				ctrl.DragDrop -= OnDragDrop;
				ctrl.DragDrop += OnDragDrop;
				ctrl.ControlAdded -= OnChildControlAddedForDrop;
				ctrl.ControlAdded += OnChildControlAddedForDrop;
			}
			catch
			{
			}
			foreach (Control child in ctrl.Controls)
			{
				EnableFileDropRecursive(child);
			}
		}

		private void OnChildControlAddedForDrop(object sender, ControlEventArgs e)
		{
			if (e != null && e.Control != null)
			{
				EnableFileDropRecursive(e.Control);
			}
		}

		private void PositionScrollButton()
		{
			if (scrollBottomButton != null && messageHost != null)
			{
				scrollBottomButton.Location = new Point(
					Math.Max(12, messageHost.Right - scrollBottomButton.Width - 28),
					Math.Max(60, messageHost.Bottom - scrollBottomButton.Height - 12));
				scrollBottomButton.BringToFront();
			}
		}

		private void UpdateScrollFollowState()
		{
			if (programmaticScrolling || messageHost == null || messageList == null)
			{
				return;
			}
			int maxScrollY = Math.Max(0, (messageList.Height + messageHost.Padding.Vertical) - messageHost.ClientSize.Height);
			if (maxScrollY <= 4)
			{
				autoFollowScroll = true;
				if (scrollBottomButton != null)
				{
					scrollBottomButton.Visible = false;
				}
				return;
			}
			int currentScrollY = Math.Max(0, -messageHost.AutoScrollPosition.Y);
			bool nearBottom = currentScrollY >= maxScrollY - 80;
			autoFollowScroll = nearBottom;
			if (scrollBottomButton != null)
			{
				scrollBottomButton.Visible = !nearBottom;
				PositionScrollButton();
			}
		}

		private void OnMessageHostMouseWheel(object sender, MouseEventArgs e)
		{
			if ((Control.ModifierKeys & Keys.Control) == Keys.Control)
			{
				float next = chatFontSize + (e.Delta > 0 ? 0.5f : -0.5f);
				next = Math.Max(8f, Math.Min(16f, next));
				if (Math.Abs(next - chatFontSize) > 0.05f)
				{
					chatFontSize = next;
					foreach (Control ctrl in messageList.Controls)
					{
						ChatMessageView view = ctrl as ChatMessageView;
						if (view != null)
						{
							view.SetFontSize(chatFontSize);
						}
					}
					LayoutTranscript();
					SetStatus("字体大小：" + chatFontSize.ToString("F1") + " pt（Ctrl+滚轮可调）");
				}
			}
			else
			{
				BeginInvoke(new Action(UpdateScrollFollowState));
			}
		}

		private Button MakeFlatButton(string text, int width, EventHandler onClick)
		{
			Button button = new Button();
			button.Text = text;
			int measured = TextRenderer.MeasureText(text, Font).Width + S(16);
			button.Width = Math.Max(S(width), measured);
			button.Height = S(34);
			button.Padding = new Padding(0);
			button.FlatStyle = FlatStyle.Flat;
			button.BackColor = HeaderColor;
			button.ForeColor = TextColor;
			button.Margin = new Padding(0, 0, S(3), 0);
			button.Cursor = Cursors.Hand;
			button.FlatAppearance.BorderSize = 0;
			button.FlatAppearance.MouseOverBackColor = Color.FromArgb(225, 237, 234);
			button.FlatAppearance.MouseDownBackColor = Color.FromArgb(204, 225, 220);
			button.Click += onClick;
			return button;
		}

		private void UpdateFooterHeight()
		{
			attachmentBar.Parent.Height = (attachmentBar.Visible ? attachmentBar.Height : 0) + S(152);
		}

		private void RefreshSessionSelector(string selectId)
		{
			RefreshSessionSelector(selectId, null);
		}

		private void RefreshSessionSelector(string selectId, List<StoredConversation> preloadedSessions)
		{
			if (sessionSelector == null)
			{
				return;
			}
			loadingSessions = true;
			try
			{
				List<StoredConversation> sessions = preloadedSessions ?? ConversationStore.ListSessions(root);
				if (conversation != null)
				{
					int existingIdx = sessions.FindIndex(delegate(StoredConversation s) { return string.Equals(s.Id, conversation.Id, StringComparison.Ordinal); });
					if (existingIdx >= 0)
					{
						sessions[existingIdx] = conversation;
					}
					else
					{
						sessions.Insert(0, conversation);
					}
				}
				sessionSelector.BeginUpdate();
				sessionSelector.DataSource = null;
				sessionSelector.DataSource = sessions;
				string targetId = selectId ?? (conversation != null ? conversation.Id : null);
				for (int i = 0; i < sessions.Count; i++)
				{
					if (string.Equals(sessions[i].Id, targetId, StringComparison.Ordinal))
					{
						sessionSelector.SelectedIndex = i;
						break;
					}
				}
				sessionSelector.EndUpdate();
			}
			finally
			{
				loadingSessions = false;
			}
		}

		private void OnSessionSelected(object sender, EventArgs e)
		{
			if (loadingSessions || busy)
			{
				return;
			}
			StoredConversation selected = sessionSelector.SelectedItem as StoredConversation;
			if (selected != null && (conversation == null || !string.Equals(selected.Id, conversation.Id, StringComparison.Ordinal)))
			{
				conversation = selected;
				conversationSystemPrompt = null;
				RenderCurrentConversation();
				SetStatus("已切换到历史会话：" + selected.ToString());
			}
		}

		private void RenderCurrentConversation()
		{
			// 06 批量恢复历史气泡：屏蔽中途逐条全量排版，所有气泡建完后统一排版一次
			suppressBubbleRelayout = true;
			messageList.SuspendLayout();
			try
			{
				ClearMessageControls();
				foreach (StoredMessage message in conversation.Messages)
				{
					AddBubble(message, false);
				}
				if (conversation.Messages.Count == 0)
				{
					AddEmptyState();
				}
			}
			finally
			{
				messageList.ResumeLayout(false);
				suppressBubbleRelayout = false;
			}
			LayoutTranscript();
			autoFollowScroll = true;
			ScrollToBottom();
			if (IsHandleCreated)
			{
				BeginInvoke(new Action(delegate
				{
					if (!IsDisposed && autoFollowScroll)
					{
						RelayoutMessageList();
						ScrollToBottom();
					}
				}));
			}
			UpdateContextMeter();
			UpdateRegenerateState();
		}

		private void ClearMessageControls()
		{
			if (messageHost != null)
			{
				programmaticScrolling = true;
				try
				{
					messageHost.AutoScrollPosition = new Point(0, 0);
				}
				finally
				{
					programmaticScrolling = false;
				}
			}
			for (int i = messageList.Controls.Count - 1; i >= 0; i--)
			{
				Control ctrl = messageList.Controls[i];
				messageList.Controls.RemoveAt(i);
				ctrl.Dispose();
			}
			if (messageList != null && messageHost != null)
			{
				messageList.Location = new Point(messageHost.Padding.Left, messageHost.Padding.Top);
				messageList.Height = 1;
			}
		}

		private void RemoveEmptyStateIfPresent()
		{
			if (dropButton == null) return;
			dropButton.Dispose();
			dropButton = null;
		}

		private void LoadConversation(string mode)
		{
			List<StoredConversation> sessions = ConversationStore.ListSessions(root);
			conversation = ConversationStore.Load(root, "code", sessions);
			conversationSystemPrompt = null;
			RefreshSessionSelector(conversation.Id, sessions);
			RenderCurrentConversation();
		}

		private void AddEmptyState()
		{
			dropButton = MakeFlatButton("拖入文件，或点击添加", 224, OnAttach);
			dropButton.Enabled = attachButton.Enabled;
			dropButton.Height = S(94);
			dropButton.TextAlign = ContentAlignment.BottomCenter;
			dropButton.Padding = new Padding(0, 0, 0, S(10));
			dropButton.BackColor = PageColor;
			dropButton.ForeColor = MutedColor;
			dropButton.Paint += delegate(object sender, PaintEventArgs e)
			{
				Graphics g = e.Graphics;
				g.SmoothingMode = SmoothingMode.AntiAlias;
				g.TranslateTransform(dropButton.Width / 2f - S(15), S(12));
				g.ScaleTransform(dpiScale, dpiScale);
				using (Pen pen = new Pen(dropButton.Enabled ? AccentColor : BorderColor, 1.8f))
				{
					pen.LineJoin = LineJoin.Round;
					g.DrawPolygon(pen, new Point[] { new Point(0, 0), new Point(20, 0), new Point(30, 10), new Point(30, 38), new Point(0, 38) });
					g.DrawLines(pen, new Point[] { new Point(20, 0), new Point(20, 10), new Point(30, 10) });
					g.DrawLine(pen, 9, 22, 21, 22);
					g.DrawLine(pen, 15, 16, 15, 28);
				}
			};
			messageList.Controls.Add(dropButton);
		}

		private int ComputeBubbleWidth()
		{
			if (messageHost == null) return 600;
			int sbReserve = SystemInformation.VerticalScrollBarWidth + 8;
			return Math.Max(220, messageHost.ClientSize.Width - messageHost.Padding.Horizontal - sbReserve);
		}

		private void AddBubble(StoredMessage message)
		{
			AddBubble(message, true);
		}

		private void AddBubble(StoredMessage message, bool layoutNow)
		{
			int num = ComputeBubbleWidth();
			ChatMessageView chatMessageView = new ChatMessageView(message.Role == "assistant", message.Content ?? "", num, chatFontSize);
			chatMessageView.CopySucceeded += SetStatus;
			chatMessageView.RunCodeRequested += OnRunCodePreviewRequested;
			chatMessageView.HeightChanged += OnBubbleHeightChanged;
			messageList.Controls.Add(chatMessageView);
			if (layoutNow)
			{
				LayoutTranscript();
			}
		}

		private void OnBubbleHeightChanged(object sender, EventArgs e)
		{
			if (suppressBubbleRelayout)
			{
				return;
			}
			RelayoutMessageList(sender as Control);
			if (autoFollowScroll && !IsDisposed)
			{
				ScrollToBottom();
			}
		}

		private void RelayoutMessageList()
		{
			RelayoutMessageList(null);
		}

		private void RelayoutMessageList(Control changedControl)
		{
			if (messageHost == null || messageList == null || relayoutingMessageList)
			{
				return;
			}
			relayoutingMessageList = true;
			try
			{
				int w = ComputeBubbleWidth();
				int count = messageList.Controls.Count;
				int startIndex = 0;
				int y = 0;

				// 局部增量重排：仅某个气泡高度变化且容器宽度不变时，从该气泡开始向下排布（末尾流式气泡为 O(1)），跳过前面数百条历史消息
				if (changedControl != null && messageList.Width == w && count > 1)
				{
					int idx = messageList.Controls.IndexOf(changedControl);
					if (idx > 0 && messageList.Controls[idx - 1] != dropButton)
					{
						startIndex = idx;
						Control prev = messageList.Controls[idx - 1];
						y = prev.Location.Y + prev.Height + 8;
					}
				}

				for (int i = startIndex; i < count; i++)
				{
					Control ctrl = messageList.Controls[i];
					if (ctrl == dropButton)
					{
						y = Math.Max(0, (messageHost.ClientSize.Height - messageHost.Padding.Vertical - ctrl.Height) / 2);
						ctrl.Location = new Point((w - ctrl.Width) / 2, y);
						y += ctrl.Height;
						continue;
					}
					if (ctrl.Location.X != 0 || ctrl.Location.Y != y)
					{
						ctrl.Location = new Point(0, y);
					}
					y += ctrl.Height + 8;
				}
				int targetH = Math.Max(1, y + 12);
				if (messageList.Width != w || messageList.Height != targetH)
				{
					messageList.Size = new Size(w, targetH);
				}
				int maxScroll = Math.Max(0, (targetH + messageHost.Padding.Vertical) - messageHost.ClientSize.Height);
				int curScroll = Math.Max(0, -messageHost.AutoScrollPosition.Y);
				if (maxScroll == 0)
				{
					// 内容不足一屏时，强制归零滚动偏移并将 messageList 锚定在可视区顶部，彻底杜绝跑出屏外全白
					programmaticScrolling = true;
					try
					{
						messageHost.AutoScrollPosition = new Point(0, 0);
						Point topOrigin = new Point(messageHost.Padding.Left, messageHost.Padding.Top);
						if (messageList.Location != topOrigin)
						{
							messageList.Location = topOrigin;
						}
					}
					finally
					{
						programmaticScrolling = false;
					}
				}
				else if (curScroll > maxScroll || messageList.Bottom <= 0)
				{
					programmaticScrolling = true;
					try
					{
						messageHost.AutoScrollPosition = new Point(0, maxScroll);
					}
					finally
					{
						programmaticScrolling = false;
					}
				}
			}
			finally
			{
				relayoutingMessageList = false;
			}
		}

		private void LayoutTranscript()
		{
			if (messageHost == null)
			{
				return;
			}
			int num = ComputeBubbleWidth();
			messageList.Width = num;
			foreach (Control control in messageList.Controls)
			{
				ChatMessageView view = control as ChatMessageView;
				if (view != null)
				{
					view.SetWidth(num);
				}
				else if (control != dropButton)
				{
					control.Width = num;
				}
			}
			RelayoutMessageList();
		}

		private void OnNewChat(object sender, EventArgs e)
		{
			if (busy)
			{
				return;
			}
			if (conversation != null && conversation.Messages.Count > 0)
			{
				ConversationStore.Save(root, conversation);
			}
			conversation = new StoredConversation { Mode = "code" };
			conversationSystemPrompt = null;
			ClearAttachments();
			RefreshSessionSelector(conversation.Id);
			RenderCurrentConversation();
			SetStatus("已新建对话（旧对话已自动保存）");
			input.Focus();
		}

		private void OnExportMarkdown(object sender, EventArgs e)
		{
			ContextMenuStrip menu = new ContextMenuStrip();
			menu.Items.Add("搜索历史对话 (Ctrl+F)", null, delegate { OpenHistorySearchDialog(); });
			menu.Items.Add(new ToolStripSeparator());
			bool hasMsg = (conversation != null && conversation.Messages.Count > 0);
			ToolStripItem i1 = menu.Items.Add("导出最后回答为 Word (.docx)", null, delegate { ExportLatestOffice(".docx"); });
			ToolStripItem i2 = menu.Items.Add("导出最后回答为 Excel (.xlsx)", null, delegate { ExportLatestOffice(".xlsx"); });
			ToolStripItem i3 = menu.Items.Add("导出最后回答为 PPT (.pptx)", null, delegate { ExportLatestOffice(".pptx"); });
			menu.Items.Add(new ToolStripSeparator());
			ToolStripItem i4 = menu.Items.Add("导出完整对话为精美 HTML 复习笔记 (.html)", null, delegate { ExportFullConversation(".html"); });
			ToolStripItem i5 = menu.Items.Add("导出完整对话为 Word (.docx)", null, delegate { ExportFullConversation(".docx"); });
			ToolStripItem i6 = menu.Items.Add("导出完整对话为 Markdown (.md)", null, delegate { ExportFullConversation(".md"); });
			i1.Enabled = i2.Enabled = i3.Enabled = i4.Enabled = i5.Enabled = i6.Enabled = hasMsg;
			menu.Show(exportButton, new Point(0, exportButton.Height));
		}

		private void OpenHistorySearchDialog()
		{
			if (busy) return;
			using (HistorySearchDialog dlg = new HistorySearchDialog(root))
			{
				if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedSessionId))
				{
					SwitchToSessionById(dlg.SelectedSessionId);
				}
			}
		}

		private void SwitchToSessionById(string sessionId)
		{
			List<StoredConversation> sessions = ConversationStore.ListSessions(root);
			foreach (StoredConversation s in sessions)
			{
				if (string.Equals(s.Id, sessionId, StringComparison.Ordinal))
				{
					conversation = s;
					conversationSystemPrompt = null;
					RefreshSessionSelector(s.Id);
					RenderCurrentConversation();
					SetStatus("已跳转到历史会话：" + s.ToString());
					break;
				}
			}
		}

		private string GetLatestAssistantContent()
		{
			if (conversation == null || conversation.Messages == null) return "";
			for (int i = conversation.Messages.Count - 1; i >= 0; i--)
			{
				if (string.Equals(conversation.Messages[i].Role, "assistant", StringComparison.OrdinalIgnoreCase) &&
					!string.IsNullOrWhiteSpace(conversation.Messages[i].Content))
				{
					return conversation.Messages[i].Content;
				}
			}
			return "";
		}

		private void ExportLatestOffice(string ext)
		{
			string content = GetLatestAssistantContent();
			if (string.IsNullOrWhiteSpace(content))
			{
				SetStatus("没有可导出的助手回答");
				return;
			}
			string filter = (ext == ".docx") ? "Word 文档|*.docx" : ((ext == ".xlsx") ? "Excel 表格|*.xlsx" : "PowerPoint 演示文稿|*.pptx");
			using (SaveFileDialog dlg = new SaveFileDialog
			{
				Title = "导出为 " + ext.ToUpperInvariant(),
				Filter = filter,
				FileName = "AiDesk-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ext
			})
			{
				if (dlg.ShowDialog(this) == DialogResult.OK)
				{
					if (ext == ".docx")
					{
						OfficeSuite.ExportMarkdownToDocx(conversation.Title, content, dlg.FileName);
					}
					else if (ext == ".xlsx")
					{
						OfficeSuite.ExportMarkdownTablesToXlsx(content, dlg.FileName);
					}
					else
					{
						OfficeSuite.ExportOutlineToPptx(conversation.Title, content, dlg.FileName);
					}
					lastGeneratedOfficeFile = dlg.FileName;
					UpdateRegenerateState();
					SetStatus("已导出：" + Path.GetFileName(dlg.FileName));
				}
			}
		}

		private void OnPreviewAttachment(object sender, EventArgs e)
		{
			PendingAttachment sel = SelectedAttachment();
			if (sel != null && !string.IsNullOrEmpty(sel.Path) && File.Exists(sel.Path))
			{
				using (PreviewForm pf = new PreviewForm(root, sel.Path))
				{
					pf.ShowDialog(this);
				}
			}
		}

		private void OnPreviewGenerated(object sender, EventArgs e)
		{
			if (!string.IsNullOrEmpty(lastGeneratedOfficeFile) && File.Exists(lastGeneratedOfficeFile))
			{
				using (PreviewForm pf = new PreviewForm(root, lastGeneratedOfficeFile))
				{
					pf.ShowDialog(this);
				}
			}
		}

		private void ExportFullConversation(string ext)
		{
			string filter = (ext == ".docx") ? "Word 文档|*.docx" : ((ext == ".html") ? "HTML 复习笔记|*.html" : "Markdown 文档|*.md|文本文件|*.txt");
			using (SaveFileDialog dlg = new SaveFileDialog
			{
				Title = "导出完整对话",
				Filter = filter,
				FileName = "AiDesk-复习笔记-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ext
			})
			{
				if (dlg.ShowDialog(this) == DialogResult.OK)
				{
					if (ext == ".html")
					{
						string html = ConversationStore.ExportToPrettyHtml(conversation);
						File.WriteAllText(dlg.FileName, html, new UTF8Encoding(false));
					}
					else if (ext == ".docx")
					{
						string md = ConversationStore.ExportMarkdown(conversation);
						OfficeSuite.ExportMarkdownToDocx(conversation.Title, md, dlg.FileName);
					}
					else
					{
						string md = ConversationStore.ExportMarkdown(conversation);
						File.WriteAllText(dlg.FileName, md, new UTF8Encoding(false));
					}
					SetStatus("已导出：" + Path.GetFileName(dlg.FileName));
				}
			}
		}

		private void OnCaptureScreen(object sender, EventArgs e)
		{
			CaptureScreenAsync(false);
		}

		private async void CaptureScreenAsync(bool fromGlobalHotkey)
		{
			if (busy || capturingScreen)
			{
				return;
			}
			capturingScreen = true;
			bool wasForeground = !fromGlobalHotkey || (Form.ActiveForm == this && WindowState != FormWindowState.Minimized);
			FormWindowState prevState = WindowState;
			double prevOpacity = Opacity;
			if (wasForeground)
			{
				Opacity = 0;
				await Task.Delay(180);
			}
			string captured = null;
			try
			{
				using (ScreenCaptureForm cap = new ScreenCaptureForm())
				{
					if (cap.ShowDialog() == DialogResult.OK)
					{
						captured = cap.CapturedPath;
					}
				}
			}
			finally
			{
				if (wasForeground)
				{
					Opacity = prevOpacity;
					WindowState = prevState;
					Activate();
				}
				capturingScreen = false;
			}
			if (!string.IsNullOrEmpty(captured))
			{
				await AddAttachment(captured);
			}
		}

		private void OnDragEnter(object sender, DragEventArgs e)
		{
			if (!busy && e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
			{
				e.Effect = DragDropEffects.Copy;
			}
			else
			{
				e.Effect = DragDropEffects.None;
			}
		}

		private async void OnDragDrop(object sender, DragEventArgs e)
		{
			if (busy || e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop))
			{
				return;
			}
			string[] items = e.Data.GetData(DataFormats.FileDrop) as string[];
			if (items == null || items.Length == 0)
			{
				return;
			}
			List<string> filesToAdd = new List<string>();
			foreach (string entry in items)
			{
				if (File.Exists(entry))
				{
					filesToAdd.Add(entry);
				}
				else if (Directory.Exists(entry))
				{
					try
					{
						int addedFromDir = 0;
						foreach (string sub in Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories))
						{
							if (sub.IndexOf("\\.git\\", StringComparison.OrdinalIgnoreCase) < 0 && sub.IndexOf("\\bin\\", StringComparison.OrdinalIgnoreCase) < 0 && sub.IndexOf("\\obj\\", StringComparison.OrdinalIgnoreCase) < 0 && sub.IndexOf("\\node_modules\\", StringComparison.OrdinalIgnoreCase) < 0)
							{
								filesToAdd.Add(sub);
								addedFromDir++;
								if (addedFromDir >= 8)
								{
									break;
								}
							}
						}
					}
					catch
					{
					}
				}
			}
			if (filesToAdd.Count == 0)
			{
				return;
			}
			List<Task> tasks = new List<Task>();
			foreach (string file in filesToAdd)
			{
				tasks.Add(AddAttachment(file));
			}
			await Task.WhenAll(tasks);
		}

		private async void OnSend(object sender, EventArgs e)
		{
			await SendAsync();
		}

		private async void OnRegenerate(object sender, EventArgs e)
		{
			if (busy || conversation == null || conversation.Messages.Count == 0)
			{
				return;
			}
			// 若最后一条是助手消息，移除它并重新生成上一条用户消息的回复
			int lastIdx = conversation.Messages.Count - 1;
			if (string.Equals(conversation.Messages[lastIdx].Role, "assistant", StringComparison.OrdinalIgnoreCase))
			{
				conversation.Messages.RemoveAt(lastIdx);
				if (messageList.Controls.Count > 0)
				{
					Control lastCtrl = messageList.Controls[messageList.Controls.Count - 1];
					messageList.Controls.RemoveAt(messageList.Controls.Count - 1);
					lastCtrl.Dispose();
				}
			}
			if (conversation.Messages.Count == 0)
			{
				return;
			}
			StoredMessage lastUser = conversation.Messages[conversation.Messages.Count - 1];
			if (string.Equals(lastUser.Role, "assistant", StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
			lastUserInput = lastUser.Content ?? "";
			bool isDiagOnly = string.Equals(lastUser.AttachmentType, "preview_diagnose_only", StringComparison.Ordinal);
			string prompt = isDiagOnly
				? (lastUser.Content ?? "")
				: (lastUser.Content + (string.IsNullOrWhiteSpace(lastUser.Attachment) ? "" : ("\r\n" + lastUser.Attachment)));
			await RunModelTurnAsync(prompt, !isDiagOnly && !string.IsNullOrWhiteSpace(lastUser.Attachment), null, null, isDiagOnly);
		}

		private async void OnRetry(object sender, EventArgs e)
		{
			if (!busy && canRetry && !string.IsNullOrWhiteSpace(lastUserInput))
			{
				input.Text = lastUserInput;
				canRetry = false;
				retryButton.Visible = false;
				await SendAsync();
			}
		}

		private void UpdateSendState()
		{
			if (!busy && sendButton != null)
			{
				bool flag = (!string.IsNullOrWhiteSpace(input.Text) || attachments.Exists((PendingAttachment a) => a.Ready)) && !attachments.Exists((PendingAttachment a) => !a.Ready);
				sendButton.Enabled = flag;
				sendButton.BackColor = (flag ? AccentColor : Color.FromArgb(201, 207, 218));
				sendButton.ForeColor = (flag ? Color.White : Color.FromArgb(244, 246, 249));
			}
			UpdateRegenerateState();
		}

		private void UpdateRegenerateState()
		{
			if (regenerateButton != null)
			{
				regenerateButton.Enabled = !busy && conversation != null && conversation.Messages.Count > 0;
			}
			if (previewResultButton != null)
			{
				previewResultButton.Enabled = !string.IsNullOrEmpty(lastGeneratedOfficeFile) && File.Exists(lastGeneratedOfficeFile);
			}
		}

		private void RefreshModelBadge()
		{
			if (modelLabel == null || modelLabel.IsDisposed || llama == null)
			{
				return;
			}
			string modelText = llama.ActiveModelName;
			string backend = llama.ActiveBackend;
			modelLabel.Text = string.IsNullOrWhiteSpace(backend)
				? (modelText + " · v" + Updater.CurrentVersion)
				: (modelText + " · " + backend + " · v" + Updater.CurrentVersion);
		}

		private int GetEffectiveBudget(out int effectiveCtx, out int effectiveMaxOut)
		{
			bool isCpu = llama != null && llama.IsCpuMode;
			int activeCtx = (llama != null && llama.ActiveContextSize > 0) ? llama.ActiveContextSize : config.ContextSize;
			if (isCpu && llama != null && llama.ActiveProfile != null)
			{
				activeCtx = Math.Min(activeCtx, llama.ActiveProfile.MaxContextSize);
			}
			effectiveCtx = Math.Max(2048, Math.Min(config.ContextSize, activeCtx));
			effectiveMaxOut = PromptComposer.EffectiveMaxTokens(effectiveCtx, config.MaxTokens, isCpu);
			return PromptComposer.RequestCharacterBudget(effectiveCtx, effectiveMaxOut);
		}

		private void UpdateContextMeter()
		{
			if (contextMeterLabel == null)
			{
				return;
			}
			int len = input != null ? input.TextLength : 0;
			foreach (PendingAttachment item in attachments)
			{
				if (item != null && !string.IsNullOrEmpty(item.Text))
				{
					len += item.Text.Length;
				}
			}
			int budget = PromptComposer.MaxContextCharacters;
			try
			{
				int ctx;
				int maxOut;
				budget = GetEffectiveBudget(out ctx, out maxOut);
			}
			catch
			{
			}
			contextMeterLabel.Text = "本次约 " + len + " / " + budget + " 字符";
			contextMeterLabel.ForeColor = (len > budget * 0.9) ? Color.FromArgb(186, 56, 40) : MutedColor;
		}

		internal async void OnInputKeyDown(object sender, KeyEventArgs e)
		{
			if (e.Control && e.KeyCode == Keys.V)
			{
				e.SuppressKeyPress = true;
				e.Handled = true;
				input.Focus();
				if (!(await TryPasteImage()))
				{
					input.Paste();
				}
			}
			else if (e.KeyCode == Keys.Return && !e.Shift)
			{
				e.SuppressKeyPress = true;
				e.Handled = true;
				await SendAsync();
			}
		}

		protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
		{
			if (keyData == (Keys.Control | Keys.F))
			{
				OpenHistorySearchDialog();
				return true;
			}
			if (keyData == (Keys.V | Keys.Control) && !(base.ActiveControl is TextBox))
			{
				OnInputKeyDown(this, new KeyEventArgs(keyData));
				return true;
			}
			return base.ProcessCmdKey(ref msg, keyData);
		}

		private async Task<bool> TryPasteImage()
		{
			List<string> files;
			try
			{
				files = ClipboardImages.SaveAllIfPresent(root);
			}
			catch (Exception ex)
			{
				SetStatus("剪贴板读取失败：" + ex.Message);
				return true;
			}
			if (files == null || files.Count == 0)
			{
				return false;
			}
			List<Task> tasks = new List<Task>();
			foreach (string path in files)
			{
				tasks.Add(AddAttachment(path));
			}
			await Task.WhenAll(tasks);
			return true;
		}

		private async Task AddAttachment(string path)
		{
			CancelWarmup();
			bool isImage = IsImageFile(path);
			PendingAttachment item = new PendingAttachment
			{
				Path = path,
				Name = Path.GetFileName(path),
				DisplayName = Path.GetFileName(path),
				IsImage = isImage
			};
			attachments.Add(item);
			RefreshAttachments(item);
			if (item.IsDocument)
			{
				CancellationTokenSource mineruCancellation = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
				ocrTasks.Add(item, mineruCancellation);
				int queuePos = ocrTasks.Count;
				SetStatus(queuePos > 1 ? string.Format("已加入批量识别队列（共 {0} 项）：{1}", queuePos, item.Name) : ("正在识别 " + item.Name));
				UpdateSendState();
				bool acquired = false;
				try
				{
					await ocrSemaphore.WaitAsync(mineruCancellation.Token);
					acquired = true;
					if (!attachments.Contains(item))
					{
						return;
					}
					int remaining = ocrTasks.Count;
					SetStatus(remaining > 1 ? string.Format("正在批量识别（队列剩余 {0} 项）：{1}...", remaining, item.Name) : ("正在识别 " + item.Name + "..."));
					System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
					string text = await Task.Run(() => MinerU.ConvertToMarkdown(root, path, mineruCancellation.Token), mineruCancellation.Token);
					sw.Stop();
					if (attachments.Contains(item))
					{
						item.SetText(text);
						edited.Remove(item);
						int left = Math.Max(0, ocrTasks.Count - 1);
						SetStatus(left > 0 ? string.Format("已完成 {0}（{1}ms），队列剩余 {2} 项...", item.Name, sw.ElapsedMilliseconds, left) : ("识别完成（" + sw.ElapsedMilliseconds + "ms），可查看和编辑"));
					}
					return;
				}
				catch (OperationCanceledException)
				{
					item.Error = "识别已取消，请重新添加文件";
					item.OcrFailed = true;
					return;
				}
				catch (Exception ex2)
				{
					item.Error = ex2.Message;
					item.OcrFailed = true;
					SetStatus("识别失败：" + ex2.Message);
					return;
				}
				finally
				{
					if (acquired)
					{
						ocrSemaphore.Release();
					}
					ocrTasks.Remove(item);
					mineruCancellation.Dispose();
					RefreshAttachments(attachments.Contains(item) ? item : SelectedAttachment());
					UpdateSendState();
					UpdateContextMeter();
				}
			}
			try
			{
				item.SetText(InputFiles.ReadTextFile(path));
				item.DisplayName = Path.Combine(Path.GetFileName(Path.GetDirectoryName(path)), Path.GetFileName(path));
				item.Name = item.DisplayName;
			}
			catch (Exception ex3)
			{
				item.Error = ex3.Message;
			}
			RefreshAttachments(item);
			UpdateContextMeter();
			SetStatus(item.Ready ? "文本已添加" : item.Error);
		}

		private PendingAttachment SelectedAttachment()
		{
			return attachmentList.SelectedItem as PendingAttachment;
		}

		private void ShowSelectedAttachment()
		{
			loadingAttachment = true;
			PendingAttachment pendingAttachment = SelectedAttachment();
			attachmentEditor.Text = ((pendingAttachment == null) ? "" : (pendingAttachment.Error ?? pendingAttachment.Text ?? ""));
			attachmentEditor.ReadOnly = pendingAttachment == null || !pendingAttachment.Ready;
			loadingAttachment = false;
		}

		private void RefreshAttachments(PendingAttachment selected)
		{
			if (selected == null || !attachments.Contains(selected))
			{
				selected = SelectedAttachment();
			}
			if (selected == null || !attachments.Contains(selected))
			{
				selected = ((attachments.Count > 0) ? attachments[attachments.Count - 1] : null);
			}
			attachmentList.BeginUpdate();
			attachmentList.DataSource = null;
			attachmentList.DataSource = attachments.ToArray();
			attachmentList.SelectedItem = selected;
			attachmentList.EndUpdate();
			if (attachmentCountLabel != null)
			{
				attachmentCountLabel.Text = string.Format("待发 {0} 项", attachments.Count);
			}
			attachmentBar.Visible = attachments.Count > 0;
			UpdateFooterHeight();
			ShowSelectedAttachment();
		}

		private void ClearAttachments()
		{
			CancelOcrTasks();
			attachments.Clear();
			edited.Clear();
			RefreshAttachments(null);
			UpdateContextMeter();
		}

		private void OnClearAttachments(object sender, EventArgs e)
		{
			if (!busy && attachments.Count > 0)
			{
				ClearAttachments();
				UpdateSendState();
				SetStatus("已清空所有附件");
			}
		}

		private void OnRemoveAttachment(object sender, EventArgs e)
		{
			PendingAttachment pendingAttachment = SelectedAttachment();
			if (pendingAttachment != null)
			{
				CancellationTokenSource taskCts;
				if (ocrTasks.TryGetValue(pendingAttachment, out taskCts) && taskCts != null)
				{
					try { taskCts.Cancel(); } catch { }
				}
				attachments.Remove(pendingAttachment);
				edited.Remove(pendingAttachment);
				RefreshAttachments((attachments.Count > 0) ? attachments[attachments.Count - 1] : null);
				UpdateSendState();
				UpdateContextMeter();
			}
		}

		private void CancelOcrTasks()
		{
			foreach (KeyValuePair<PendingAttachment, CancellationTokenSource> ocrTask in ocrTasks)
			{
				ocrTask.Value.Cancel();
				ocrTask.Key.Error = "识别已取消，请重新添加文件";
				ocrTask.Key.OcrFailed = true;
			}
			ocrTasks.Clear();
		}

		private async void OnAttach(object sender, EventArgs e)
		{
			using (OpenFileDialog dialog = new OpenFileDialog
			{
				Title = "选择题目截图、Office 文档(Word/Excel/PPT)、PDF 或代码文件",
				Multiselect = true,
				Filter = "文档、表格、PPT、图片和代码|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.pdf;*.docx;*.doc;*.xlsx;*.xls;*.pptx;*.ppt;*.csv;*.txt;*.md;*.py;*.c;*.h;*.cpp;*.hpp;*.java;*.js;*.jsx;*.ts;*.tsx;*.html;*.css;*.json;*.xml;*.yaml;*.yml;*.sql;*.cs;*.go;*.rs;*.sh;*.bat;*.ps1;*.vue|所有文件|*.*"
			})
			{
				if (dialog.ShowDialog(this) == DialogResult.OK)
				{
					string[] fileNames = dialog.FileNames;
					List<Task> tasks = new List<Task>();
					foreach (string path in fileNames)
					{
						tasks.Add(AddAttachment(path));
					}
					await Task.WhenAll(tasks);
				}
			}
		}

		private async void OnProject(object sender, EventArgs e)
		{
			using (FolderBrowserDialog dialog = new FolderBrowserDialog
			{
				Description = "选择代码项目文件夹（单次扫描生成 RepoMap 骨架地图并批量入库混合 RAG 知识库）"
			})
			{
				if (dialog.ShowDialog(this) != DialogResult.OK)
				{
					return;
				}
				string selectedDir = dialog.SelectedPath;
				SetStatus("正在后台扫描项目并批量建立索引...");
				int scannedFiles = 0;
				int kbFiles = 0;
				int kbChunks = 0;
				List<string> allFiles = null;
				string repoMapText = null;
				await Task.Run(delegate
				{
					allFiles = RepoMap.EnumerateProjectFiles(selectedDir);
					repoMapText = RepoMap.BuildProjectSkeleton(selectedDir, allFiles, 3600, out scannedFiles);
					if (knowledgeBase != null)
					{
						kbChunks = knowledgeBase.IndexFilesBatch(selectedDir, allFiles, out kbFiles);
					}
				});
				activeRepoMap = repoMapText;
				UpdateKbButtonLabel();

				HashSet<string> extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
				{
					".cs", ".py", ".js", ".jsx", ".ts", ".tsx", ".java", ".c", ".h", ".cpp",
					".hpp", ".go", ".rs", ".json", ".xml", ".yaml", ".yml", ".sql", ".html", ".css",
					".vue"
				};
				int count = 0;
				if (allFiles != null)
				{
					for (int i = 0; i < allFiles.Count; i++)
					{
						string path = allFiles[i];
						string ext = Path.GetExtension(path) ?? "";
						if (extensions.Contains(ext) && !attachments.Exists((PendingAttachment a) => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)))
						{
							await AddAttachment(path);
							count++;
							if (count >= 8)
							{
								break;
							}
						}
					}
				}
				if (scannedFiles > 0 || kbFiles > 0 || count > 0)
				{
					SetStatus(string.Format("项目已加载：单次扫描 {0} 个源码文件，知识库批量索引 {1} 篇（{2} 切片），已附加前 {3} 个核心文件", scannedFiles, kbFiles, kbChunks, count));
				}
				else
				{
					SetStatus("没有找到可添加的代码文件");
				}
			}
		}

		private void OnTemplate(object sender, EventArgs e)
		{
			string text = "";
			switch (promptTemplate.SelectedIndex)
			{
			case 1:
				text = "请帮我生成或修改 Office 文件（可直接拖入 .docx / .xlsx / .pptx 附件）：\r\n要求：";
				break;
			case 2:
				text = "请用 Python 编写一个完整可运行的网页爬虫代码：\r\n目标网址或页面类型：\r\n需要提取的字段：\r\n（如有网页 HTML 片段可直接粘贴在下方）\r\n";
				break;
			case 3:
				text = "请根据下面的需求编写完整、可运行的代码并附上简要使用说明：\r\n";
				break;
			case 4:
				text = "请定位并修复下面代码的问题，给出修改后的完整代码和原因：\r\n";
				break;
			case 5:
				text = "请解释下面代码的功能、输入输出和关键逻辑：\r\n";
				break;
			case 6:
				text = "请根据下面的代码和错误日志定位原因，给出修复方法：\r\n";
				break;
			case 7:
				text = "请审查下面的代码，优先指出可复现的错误和边界问题，并给出最小修改：\r\n";
				break;
			case 8:
				promptTemplate.SelectedIndex = 0;
				OpenFormStudio();
				return;
			}
			if (text.Length > 0)
			{
				input.Text = ReplaceOrPrependTemplatePrefix(input.Text, text);
				input.Focus();
				input.SelectionStart = input.TextLength;
				promptTemplate.SelectedIndex = 0;
			}
		}

		private static readonly string[] KnownTemplatePrefixes = new string[]
		{
			"请帮我生成或修改 Office 文件（可直接拖入 .docx / .xlsx / .pptx 附件）：\r\n要求：",
			"请用 Python 编写一个完整可运行的网页爬虫代码：\r\n目标网址或页面类型：\r\n需要提取的字段：\r\n（如有网页 HTML 片段可直接粘贴在下方）\r\n",
			"请根据下面的需求编写完整、可运行的代码并附上简要使用说明：\r\n",
			"请定位并修复下面代码的问题，给出修改后的完整代码和原因：\r\n",
			"请解释下面代码的功能、输入输出和关键逻辑：\r\n",
			"请根据下面的代码和错误日志定位原因，给出修复方法：\r\n",
			"请审查下面的代码，优先指出可复现的错误和边界问题，并给出最小修改：\r\n"
		};

		internal static string ReplaceOrPrependTemplatePrefix(string currentText, string newPrefix)
		{
			string body = currentText ?? "";
			string normBody = body.Replace("\r\n", "\n");
			bool stripped = true;
			while (stripped)
			{
				stripped = false;
				for (int i = 0; i < KnownTemplatePrefixes.Length; i++)
				{
					string normPref = KnownTemplatePrefixes[i].Replace("\r\n", "\n");
					if (normBody.StartsWith(normPref, StringComparison.Ordinal))
					{
						normBody = normBody.Substring(normPref.Length);
						stripped = true;
						break;
					}
				}
			}
			string restored = normBody.Replace("\n", "\r\n");
			return (newPrefix ?? "") + restored;
		}

		private async Task SendAsync()
		{
			if (busy)
			{
				return;
			}
			string prompt;
			string display;
			bool preRecalled;
			try
			{
				int curCtx;
				int curMaxOut;
				int curBudget = GetEffectiveBudget(out curCtx, out curMaxOut);
				prompt = PromptComposer.ComposeForTurn(input.Text, attachments, false, false, curBudget, out display, out preRecalled);
			}
			catch (Exception ex)
			{
				SetStatus(ex.Message);
				return;
			}
			lastUserInput = input.Text;
			canRetry = false;
			retryButton.Visible = false;
			List<PendingAttachment> attachmentSnapshot = new List<PendingAttachment>(attachments);
			if (attachmentSnapshot.Count > 0)
			{
				lastTurnAttachmentPaths = new List<string>();
				foreach (PendingAttachment att in attachmentSnapshot)
				{
					if (!string.IsNullOrEmpty(att.Path)) lastTurnAttachmentPaths.Add(att.Path);
				}
			}
			StoredMessage userMessage = new StoredMessage
			{
				Role = "user",
				Content = display,
				Attachment = prompt.Substring(display.Length).Trim(),
				AttachmentType = "context"
			};
			conversation.Messages.Add(userMessage);
			RemoveEmptyStateIfPresent();
			AddBubble(userMessage);
			autoFollowScroll = true;
			ScrollToBottom();
			input.Clear();
			ClearAttachments();
			await RunModelTurnAsync(prompt, attachmentSnapshot.Count > 0, userMessage, attachmentSnapshot);
		}

		private async Task RunModelTurnAsync(string prompt, bool hasAttachment, StoredMessage rollbackUserMessage, List<PendingAttachment> rollbackAttachments, bool diagnosticOnly = false)
		{
			CancelWarmup();
			busy = true;
			requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
			SetBusy(true);
			StoredMessage assistantMessage = new StoredMessage
			{
				Role = "assistant",
				Content = ""
			};
			conversation.Messages.Add(assistantMessage);
			ChatMessageView bubble = (streamBubble = AddStreamingBubble());
			BeginStreamAttempt();
			int attemptId = streamAttemptId;
			streamTimer.Start();
			bubble.SetStatus("生成中");
			try
			{
				// v2.5.0: 0ms 零模型确定性直通快车道（诊断专用模式跳过快车道）
				string instantAnswer = diagnosticOnly ? null : AgentToolbox.TryInstantFastPath(root, prompt, hasAttachment);
				if (!string.IsNullOrEmpty(instantAnswer))
				{
					streamTimer.Stop();
					assistantMessage.Content = instantAnswer;
					bubble.SetContent(instantAnswer);
					bubble.SetStatus("");
					messageList.PerformLayout();
					messageHost.PerformLayout();
					if (autoFollowScroll) ScrollToBottom();
					ConversationStore.SaveBackground(root, conversation);
					RefreshSessionSelector(conversation.Id);
					SetStatus("就绪 · 本地直通计算");
					return;
				}
				SetStatus((llama.ActiveMode == "code") ? "正在回答..." : ("正在加载" + config.CodeModelName + "..."));
				await llama.EnsureRunningAsync("code", requestCancellation.Token);
				RefreshModelBadge();
				IEnumerable<StoredMessage> historyForTurn = diagnosticOnly
					? Enumerable.Empty<StoredMessage>()
					: conversation.Messages.Take(Math.Max(0, conversation.Messages.Count - 2));
				string dominantLang = diagnosticOnly ? null : PromptComposer.DetectDominantLanguage(historyForTurn, prompt);
				UserIntent turnIntent = diagnosticOnly ? UserIntent.CodeFix : PromptComposer.ClassifyIntent(hasAttachment, prompt, lastTurnAttachmentPaths);
				// v2.6.0: 锁定不可变固定 System Prompt，最大化 llama-server KV Cache 前缀命中率；诊断模式使用严格只读分析指令
				conversationSystemPrompt = diagnosticOnly
					? "你是本地代码报错分析助手。严格遵守：1) 必须先清晰解释报错原因（指出具体行号/符号，区分代码语法逻辑错误与离线沙箱缺包/环境限制）；2) 严禁原样复读会产生相同报错的代码；3) 仅根据用户提供的代码快照、运行环境与错误摘要分析，严禁输出或调用任何 <tool_call>、<office_action> 或 <code_action> 标签。"
					: PromptComposer.FixedBaseSystemInstruction();
				int effectiveCtx;
				int effectiveMaxOut;
				int budget = GetEffectiveBudget(out effectiveCtx, out effectiveMaxOut);
				chat.MaxTokensOverride = effectiveMaxOut;
				string effectivePrompt = prompt;
				string turnGuidance = diagnosticOnly ? "" : PromptComposer.BuildTurnGuidance(hasAttachment, prompt, lastTurnAttachmentPaths, dominantLang);
				if (!string.IsNullOrWhiteSpace(turnGuidance))
				{
					effectivePrompt = turnGuidance + "\r\n\r\n" + effectivePrompt;
				}
				// v4.0: 超长附件走纯内存召回（诊断模式不读取额外附件）
				if (!diagnosticOnly && effectivePrompt.Length + 100 > budget)
				{
					string questionHead = !string.IsNullOrWhiteSpace(lastUserInput) ? lastUserInput.Trim() : prompt.Substring(0, Math.Min(300, prompt.Length)).Trim();
					string prefix = string.IsNullOrWhiteSpace(turnGuidance) ? questionHead : (turnGuidance + "\r\n\r\n" + questionHead);
					int materialStart = prompt.IndexOf("\r\n\r\n--- ", StringComparison.Ordinal);
					string materialBody = (materialStart >= 0) ? prompt.Substring(materialStart + 4) : prompt;
					int recallBudget = Math.Max(256, budget - prefix.Length - 120);
					string recalled = KnowledgeBase.RecallAttachment(materialBody, questionHead, recallBudget);
					if (!string.IsNullOrWhiteSpace(recalled))
					{
						effectivePrompt = prefix + "\r\n\r\n" + recalled;
					}
					else
					{
						int excerptCap = Math.Max(256, recallBudget - 40);
						string excerpt = (materialBody.Length > excerptCap) ? materialBody.Substring(0, excerptCap) : materialBody;
						effectivePrompt = prefix + "\r\n\r\n[附件内容超出上下文预算，以下为节选部分]\r\n" + excerpt;
					}
				}
				// C2: 诊断专用模式严格跳过磁盘路径反查、RepoMap 与知识库自动注入，杜绝混入无关会话/项目/附件上下文
				if (!diagnosticOnly)
				{
					string errorContext = CodeAgent.BuildErrorAnchoredContext(prompt, lastTurnAttachmentPaths);
					if (!string.IsNullOrWhiteSpace(errorContext))
					{
						effectivePrompt = errorContext + "\r\n\r\n" + effectivePrompt;
					}
					if (!string.IsNullOrWhiteSpace(activeRepoMap) && (turnIntent == UserIntent.CodeFix || turnIntent == UserIntent.CrawlerOrCoding))
					{
						if (effectivePrompt.Length + activeRepoMap.Length + 400 < budget)
						{
							effectivePrompt = activeRepoMap + "\r\n\r\n" + effectivePrompt;
						}
					}
					bool hasPriorHistory = conversation != null && conversation.Messages != null && conversation.Messages.Count > 2;
					bool skipRagForFollowUp = hasPriorHistory && !hasAttachment && PromptComposer.IsShortContextualFollowUp(lastUserInput);
					if (knowledgeBase != null && knowledgeBase.ChunkCount > 0 && !skipRagForFollowUp)
					{
						string ragQuery = !string.IsNullOrWhiteSpace(lastUserInput) ? lastUserInput : effectivePrompt.Substring(0, Math.Min(240, effectivePrompt.Length));
						if (!string.IsNullOrEmpty(dominantLang) && ragQuery.IndexOf(dominantLang, StringComparison.OrdinalIgnoreCase) < 0)
						{
							ragQuery = dominantLang + " " + ragQuery;
						}
						int ragCap = llama.IsCpuMode ? 1200 : 4200;
						int ragTopK = llama.IsCpuMode ? 2 : 5;
						// 对话历史优先于 RAG：存在多轮历史时至少保留一半预算（上限 1800 字符）给最近上下文
						int historyReserve = hasPriorHistory ? Math.Min(1800, Math.Max(800, budget / 2)) : 0;
						int ragBudget = Math.Min(ragCap, Math.Max(0, budget - effectivePrompt.Length - historyReserve - 400));
						if (ragBudget > 420)
						{
							string kbBlock = knowledgeBase.BuildRagContextBlock(ragQuery, ragTopK, ragBudget, dominantLang);
							if (!string.IsNullOrWhiteSpace(kbBlock))
							{
								effectivePrompt = kbBlock + "\r\n\r\n" + effectivePrompt;
							}
						}
					}
				}
				List<Dictionary<string, object>> messagesPayload = PromptComposer.BuildMessages(
					historyForTurn,
					effectivePrompt,
					budget,
					conversationSystemPrompt);
				double temperature = (turnIntent == UserIntent.StrictFormat) ? 0.1 : ((hasAttachment || turnIntent == UserIntent.Quiz || turnIntent == UserIntent.CodeFix) ? 0.15 : 0.22);
				int turnOutputLimit = PromptComposer.SelectOutputLimit(effectiveMaxOut, llama.IsCpuMode, hasAttachment, turnIntent, prompt);
				StreamStats stats = null;
				bool fellBackFromDraft = false;
				Exception draftError = null;
				try
				{
					int curAttempt = attemptId;
					stats = await chat.StreamAsync(messagesPayload, null, temperature, delegate(string t)
					{
						AppendStreamText(curAttempt, bubble, t);
					}, null, requestCancellation.Token, turnOutputLimit);
				}
				catch (Exception draftEx)
				{
					if (!(draftEx is OperationCanceledException) && llama.IsDraftActive)
					{
						draftError = draftEx;
					}
					else
					{
						throw;
					}
				}
				if (draftError != null)
				{
					fellBackFromDraft = true;
					BeginStreamAttempt();
					attemptId = streamAttemptId;
					int fallbackAttempt = attemptId;
					SetStatus("检测到投机加速异常，正在自动回退至原生 4B 稳定模式继续思考...");
					await llama.FallbackToPureMainModelAsync(requestCancellation.Token);
					SetStatus("已回退至原生 4B（" + llama.ActiveBackend + "），正在重新作答...");
					stats = await chat.StreamAsync(messagesPayload, null, temperature, delegate(string t)
					{
						AppendStreamText(fallbackAttempt, bubble, t);
					}, null, requestCancellation.Token, turnOutputLimit);
				}
				string answer;
				lock (streamLock)
				{
					answer = streamBuffer.ToString();
				}
				if (string.IsNullOrWhiteSpace(answer) && llama.IsDraftActive && !fellBackFromDraft)
				{
					fellBackFromDraft = true;
					BeginStreamAttempt();
					attemptId = streamAttemptId;
					int emptyFallbackAttempt = attemptId;
					SetStatus("投机加速返回空内容，正在自动回退至原生 4B 稳定模式重新思考...");
					await llama.FallbackToPureMainModelAsync(requestCancellation.Token);
					stats = await chat.StreamAsync(messagesPayload, null, temperature, delegate(string t)
					{
						AppendStreamText(emptyFallbackAttempt, bubble, t);
					}, null, requestCancellation.Token, turnOutputLimit);
					lock (streamLock) { answer = streamBuffer.ToString(); }
				}
				if (string.IsNullOrWhiteSpace(answer))
				{
					throw new InvalidOperationException("模型没有返回答案，请重试。");
				}
				if (fellBackFromDraft)
				{
					answer = answer + "\r\n\r\n[提示] *（检测到 0.6B 投机加速异常，已自动无感回退至原生 Qwen3-4B 稳定模式完成作答）*";
				}
				streamTimer.Stop();
				StreamStats activeStats = stats;
				bool blockedIncompleteActions = false;
				// T1: 多步本地工具箱闭环（<tool_call> 最多 4 轮链式调用，每轮先验证完整结束与标签闭合再执行）
				StringBuilder toolReceipts = new StringBuilder();
				Func<string, bool> confirmShell = delegate(string cmdText)
				{
					bool allowed = false;
					Invoke(new Action(delegate
					{
						DialogResult dr = MessageBox.Show(
							this,
							"模型请求执行本机系统命令：\r\n\r\n" + cmdText + "\r\n\r\n是否允许执行？",
							"工具箱安全确认",
							MessageBoxButtons.YesNo,
							MessageBoxIcon.Warning);
						allowed = (dr == DialogResult.Yes);
					}));
					return allowed;
				};
				for (int toolRound = 1; !diagnosticOnly && toolRound <= 4; toolRound++)
				{
					bool hasToolTag = answer.IndexOf("<tool_call>", StringComparison.OrdinalIgnoreCase) >= 0;
					if (!hasToolTag)
					{
						break;
					}
					if (!ChatClient.CanApplyActions(activeStats, requestCancellation.Token.IsCancellationRequested) || !HasCompleteActionBlocks(answer))
					{
						blockedIncompleteActions = true;
						break;
					}
					ToolBatchOutcome tb = AgentToolbox.ProcessToolCalls(root, answer, confirmShell);
					if (!tb.HasToolCalls)
					{
						break;
					}
					foreach (ToolExecutionResult tr in tb.Results)
					{
						toolReceipts.AppendLine(string.Format("{0} **工具 `{1}`** ({2}ms)：{3}", tr.Success ? "🔧" : "⚠️", tr.ToolName, tr.ElapsedMs, tr.SummaryLine));
					}
					SetStatus(string.Format("本地工具执行完成，正在整合结果生成回答（第 {0}/4 轮）...", toolRound));
					messagesPayload.Add(new Dictionary<string, object> { { "role", "assistant" }, { "content", answer } });
					messagesPayload.Add(new Dictionary<string, object> { { "role", "user" }, { "content", tb.ObservationPrompt } });
					StringBuilder toolFollowBuf = new StringBuilder();
					activeStats = await chat.StreamAsync(messagesPayload, null, 0.15, delegate(string t) { toolFollowBuf.Append(t); }, null, requestCancellation.Token, effectiveMaxOut);
					string nextAns = toolFollowBuf.ToString();
					if (string.IsNullOrWhiteSpace(nextAns))
					{
						answer = tb.DisplayText;
						break;
					}
					answer = nextAns;
				}
				// P1: ReAct 多步自愈闭环 + Office 硬门禁（非 Office 意图且无 Office 附件严禁执行 <office_action>；不可恢复缺源文件错误立即熔断）
				List<string> generatedOfficeFiles = new List<string>();
				List<string> actionErrors = new List<string>();
				string processedAnswer = answer;
				bool allowOfficeActions = !diagnosticOnly && (turnIntent == UserIntent.OfficeEditOrCreate || OfficeSuite.HasOfficeAttachment(lastTurnAttachmentPaths));
				bool spuriousOfficeActionBlocked = false;
				bool canRunDownstreamActions = !diagnosticOnly && !blockedIncompleteActions && ChatClient.CanApplyActions(activeStats, requestCancellation.Token.IsCancellationRequested) && HasCompleteActionBlocks(answer);
				if (canRunDownstreamActions)
				{
					if (allowOfficeActions)
					{
						processedAnswer = OfficeSuite.ProcessModelResponseActionsDetailed(root, answer, lastTurnAttachmentPaths, out generatedOfficeFiles, out actionErrors);
						int maxOfficeHeal = llama.IsCpuMode ? 1 : 2;
						for (int healAttempt = 1; healAttempt <= maxOfficeHeal && actionErrors.Count > 0 && generatedOfficeFiles.Count == 0; healAttempt++)
						{
							bool allNonRecoverable = true;
							for (int ei = 0; ei < actionErrors.Count; ei++)
							{
								if (!OfficeSuite.IsNonRecoverableActionError(actionErrors[ei]))
								{
									allNonRecoverable = false;
									break;
								}
							}
							if (allNonRecoverable)
							{
								break;
							}
							SetStatus(string.Format("检测到 Office 动作异常，正在 ReAct 自动自检修正（第 {0}/{1} 轮）...", healAttempt + 1, maxOfficeHeal + 1));
							messagesPayload.Add(new Dictionary<string, object> { { "role", "assistant" }, { "content", answer } });
							messagesPayload.Add(new Dictionary<string, object>
							{
								{ "role", "user" },
								{ "content", "你刚才输出的 <office_action> 执行或结构校验失败，错误原因：" + string.Join("；", actionErrors.ToArray()) + "。请修正 JSON 字段和语法，仅重新输出一个合法完整的 <office_action>{...}</office_action>。" }
							});
							StringBuilder retryBuf = new StringBuilder();
							activeStats = await chat.StreamAsync(messagesPayload, null, 0.1, delegate(string t) { retryBuf.Append(t); }, null, requestCancellation.Token, effectiveMaxOut);
							string retryAnswer = retryBuf.ToString();
							if (string.IsNullOrWhiteSpace(retryAnswer)) break;
							if (!ChatClient.CanApplyActions(activeStats, requestCancellation.Token.IsCancellationRequested) || !HasCompleteActionBlocks(retryAnswer))
							{
								blockedIncompleteActions = true;
								processedAnswer = retryAnswer;
								break;
							}
							List<string> retryFiles;
							List<string> retryErrors;
							string retryProcessed = OfficeSuite.ProcessModelResponseActionsDetailed(root, retryAnswer, lastTurnAttachmentPaths, out retryFiles, out retryErrors);
							answer = retryAnswer;
							actionErrors = retryErrors;
							if (retryFiles.Count > 0)
							{
								generatedOfficeFiles = retryFiles;
								processedAnswer = retryProcessed + "\r\n\r\n🔄 *（已通过 ReAct 第 " + (healAttempt + 1) + " 轮自动校验修正）*";
								break;
							}
							processedAnswer = retryProcessed;
						}
					}
					else if (answer.IndexOf("<office_action>", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						spuriousOfficeActionBlocked = true;
						processedAnswer = CodeAgent.StripResidualActionTags(answer).Trim();
					}
				}
				else if (answer.IndexOf("<office_action>", StringComparison.OrdinalIgnoreCase) >= 0 || answer.IndexOf("<code_action>", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					if (!allowOfficeActions && answer.IndexOf("<office_action>", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						spuriousOfficeActionBlocked = true;
					}
					else
					{
						blockedIncompleteActions = true;
					}
				}
				// C1: 代码生成 / 局部 Diff 补丁 + 本地沙箱自愈验证闭环（双锁门禁：仅当显式请求落盘或附带真实源码文件时才允许 <code_action>）
				bool allowCodeActions = !diagnosticOnly && PromptComposer.NeedsCodeActionProtocol(hasAttachment, prompt, lastTurnAttachmentPaths);
				if (!diagnosticOnly && !blockedIncompleteActions && ChatClient.CanApplyActions(activeStats, requestCancellation.Token.IsCancellationRequested) && HasCompleteActionBlocks(processedAnswer))
				{
					if (!allowCodeActions && processedAnswer.IndexOf("<code_action>", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						spuriousOfficeActionBlocked = true;
						processedAnswer = CodeAgent.StripResidualActionTags(processedAnswer).Trim();
					}
					else if (allowCodeActions)
					{
						CodeActionOutcome codeOutcome = CodeAgent.ProcessModelCodeActions(root, processedAnswer, lastTurnAttachmentPaths);
						processedAnswer = codeOutcome.CleanedResponse;
						string prevErrFp = codeOutcome.ErrorFingerprint;
						int maxCodeHeal = llama.IsCpuMode ? 1 : 3;
						for (int codeHeal = 1; codeHeal <= maxCodeHeal && codeOutcome.Errors.Count > 0 && !codeOutcome.VerificationSkipped; codeHeal++)
						{
							SetStatus(string.Format("沙箱检测到代码报错，正在自动诊断与自愈修复（第 {0}/{1} 轮）...", codeHeal + 1, maxCodeHeal + 1));
							string errSummary = string.Join("\r\n", codeOutcome.Errors.ToArray());
							string slicedErr = CodeAgent.BuildErrorAnchoredContext(errSummary, codeOutcome.TouchedFiles.Count > 0 ? codeOutcome.TouchedFiles : lastTurnAttachmentPaths);
							bool repeatedSameErr = (codeHeal > 1 && !string.IsNullOrEmpty(prevErrFp) && string.Equals(prevErrFp, codeOutcome.ErrorFingerprint, StringComparison.Ordinal));
							string loopGuardTip = repeatedSameErr
								? "注意：你上一轮触发了完全相同的错误，禁止重复刚才的改法，请彻底换一种实现策略！"
								: "请先定位精确出错行根因，仅用最小 patch_file 修正出错行（禁止整篇重写）。";
							messagesPayload.Add(new Dictionary<string, object> { { "role", "assistant" }, { "content", answer } });
							messagesPayload.Add(new Dictionary<string, object>
							{
								{ "role", "user" },
								{ "content", "本地沙箱校验/运行失败：\r\n" + errSummary + (string.IsNullOrEmpty(slicedErr) ? "" : ("\r\n\r\n" + slicedErr)) + "\r\n\r\n" + loopGuardTip + "请仅输出一个最小修复 <code_action>{...}</code_action>。" }
							});
							StringBuilder codeRetryBuf = new StringBuilder();
							activeStats = await chat.StreamAsync(messagesPayload, null, 0.1, delegate(string t) { codeRetryBuf.Append(t); }, null, requestCancellation.Token, effectiveMaxOut);
							string codeRetryAnswer = codeRetryBuf.ToString();
							if (string.IsNullOrWhiteSpace(codeRetryAnswer)) break;
							if (!ChatClient.CanApplyActions(activeStats, requestCancellation.Token.IsCancellationRequested) || !HasCompleteActionBlocks(codeRetryAnswer))
							{
								blockedIncompleteActions = true;
								processedAnswer = codeRetryAnswer;
								break;
							}
							prevErrFp = codeOutcome.ErrorFingerprint;
							answer = codeRetryAnswer;
							codeOutcome = CodeAgent.ProcessModelCodeActions(root, codeRetryAnswer, codeOutcome.TouchedFiles.Count > 0 ? codeOutcome.TouchedFiles : lastTurnAttachmentPaths);
							if (codeOutcome.VerificationPassed)
							{
								processedAnswer = codeOutcome.CleanedResponse + "\r\n\r\n[修复] *（已通过沙箱第 " + (codeHeal + 1) + " 轮自动诊断与验证，ExitCode=0）*";
								break;
							}
							processedAnswer = codeOutcome.CleanedResponse;
							if (codeOutcome.VerificationSkipped || codeOutcome.TouchedFiles.Count == 0)
							{
								break;
							}
						}
					}
				}
				processedAnswer = CodeAgent.StripResidualActionTags(processedAnswer).Trim();
				// 零空白三级保底：防止误触动作标签被剥离后出现空白回复
				if (string.IsNullOrWhiteSpace(processedAnswer))
				{
					if (spuriousOfficeActionBlocked && !requestCancellation.Token.IsCancellationRequested)
					{
						SetStatus("已拦截误触发的文档动作标签，正在自动切回纯文本补答...");
						List<Dictionary<string, object>> recoveryPayload = new List<Dictionary<string, object>>(messagesPayload);
						recoveryPayload.Add(new Dictionary<string, object>
						{
							{ "role", "user" },
							{ "content", "刚才系统已拦截误触发的 <office_action> 标签。请直接用中文与 Markdown 代码块回答上一轮问题，严禁输出任何 <office_action>、<code_action> 或 <tool_call> 标签。" }
						});
						StringBuilder recBuf = new StringBuilder();
						activeStats = await chat.StreamAsync(recoveryPayload, null, 0.15, delegate(string t) { recBuf.Append(t); }, null, requestCancellation.Token, effectiveMaxOut);
						processedAnswer = CodeAgent.StripResidualActionTags(recBuf.ToString()).Trim();
					}
					if (string.IsNullOrWhiteSpace(processedAnswer))
					{
						processedAnswer = PromptComposer.TryExtractFallbackTextFromSpuriousAction(answer);
					}
					if (string.IsNullOrWhiteSpace(processedAnswer))
					{
						processedAnswer = "[提示] 本轮模型未生成有效正文内容，请点击“重答”重新生成。";
					}
				}
				if (toolReceipts.Length > 0)
				{
					processedAnswer = toolReceipts.ToString().Trim() + "\r\n\r\n" + processedAnswer;
				}
				if (blockedIncompleteActions)
				{
					processedAnswer = PromptComposer.EnsureClosedCodeFence(processedAnswer) + "\r\n\r\n[安全拦截] *（本轮输出未正常结束或动作块不完整，已拦截后续工具/文件操作以防误改）*";
				}
				else if (activeStats != null && activeStats.TruncatedByLoopGuard)
				{
					processedAnswer = PromptComposer.EnsureClosedCodeFence(processedAnswer) + "\r\n\r\n[注意] *（已自动触发防复读熔断截断，避免无意义重复输出）*";
				}
				else if (activeStats != null && string.Equals(activeStats.FinishReason, "length", StringComparison.OrdinalIgnoreCase))
				{
					processedAnswer = PromptComposer.EnsureClosedCodeFence(processedAnswer) + "\r\n\r\n[提示] *（已达到单次最大输出长度，发送“继续”可接着输出剩余内容）*";
				}
				if (generatedOfficeFiles.Count > 0)
				{
					lastGeneratedOfficeFile = generatedOfficeFiles[generatedOfficeFiles.Count - 1];
				}
				if (undoOfficeButton != null)
				{
					undoOfficeButton.Enabled = OfficeSuite.HasUndoSnapshot || CodeAgent.HasUndoSnapshot;
				}
				assistantMessage.Content = processedAnswer;
				bubble.SetContent(processedAnswer);
				bubble.SetStatus("");
				LayoutTranscript();
				messageList.PerformLayout();
				messageHost.PerformLayout();
				if (autoFollowScroll)
				{
					ScrollToBottom();
				}
				ConversationStore.Save(root, conversation);
				RefreshSessionSelector(conversation.Id);
				string speedInfo = (stats != null && stats.CompletionTokens > 0)
					? (" · 首字 " + stats.FirstTokenMs + "ms · " + stats.TokensPerSecond.ToString("F1") + " t/s")
					: "";
				string officeInfo = (generatedOfficeFiles.Count > 0) ? (" · 已生成 " + Path.GetFileName(lastGeneratedOfficeFile)) : "";
				SetStatus("就绪 · " + (llama.ActiveBackend ?? "CPU") + speedInfo + officeInfo);
			}
			catch (OperationCanceledException)
			{
				streamTimer.Stop();
				string answer;
				lock (streamLock)
				{
					answer = streamBuffer.ToString();
				}
				if (string.IsNullOrWhiteSpace(answer))
				{
					answer = "[已停止生成]";
				}
				else
				{
					answer = PromptComposer.EnsureClosedCodeFence(answer);
				}
				assistantMessage.Content = answer;
				bubble.SetContent(answer);
				bubble.SetStatus("已停止");
				ConversationStore.Save(root, conversation);
				RefreshSessionSelector(conversation.Id);
				SetStatus("已停止，模型保持加载");
			}
			catch (Exception ex3)
			{
				conversation.Messages.Remove(assistantMessage);
				if (rollbackUserMessage != null)
				{
					conversation.Messages.Remove(rollbackUserMessage);
				}
				RenderCurrentConversation();
				if (rollbackUserMessage != null && lastUserInput != null)
				{
					input.Text = lastUserInput;
				}
				if (rollbackAttachments != null && rollbackAttachments.Count > 0)
				{
					attachments.AddRange(rollbackAttachments);
					RefreshAttachments(rollbackAttachments[0]);
				}
				AddErrorBubble("出错：" + ex3.Message);
				canRetry = rollbackUserMessage != null;
				retryButton.Visible = canRetry;
				SetStatus("出错：内容已保留，可重试发送");
			}
			finally
			{
				streamTimer.Stop();
				streamBubble = null;
				CancellationTokenSource cancellationTokenSource = requestCancellation;
				if (cancellationTokenSource != null)
				{
					cancellationTokenSource.Dispose();
				}
				requestCancellation = null;
				busy = false;
				SetBusy(false);
				UpdateSendState();
				UpdateContextMeter();
				input.Focus();
			}
		}

		internal static bool HasCompleteActionBlocks(string answer)
		{
			if (string.IsNullOrEmpty(answer))
			{
				return true;
			}
			string[] tagNames = new string[] { "tool_call", "office_action", "code_action" };
			for (int t = 0; t < tagNames.Length; t++)
			{
				string openTag = "<" + tagNames[t] + ">";
				string closeTag = "</" + tagNames[t] + ">";
				int pos = 0;
				while (pos < answer.Length)
				{
					int openIdx = answer.IndexOf(openTag, pos, StringComparison.OrdinalIgnoreCase);
					int closeIdx = answer.IndexOf(closeTag, pos, StringComparison.OrdinalIgnoreCase);
					if (openIdx < 0 && closeIdx < 0)
					{
						break;
					}
					if (closeIdx >= 0 && (openIdx < 0 || closeIdx < openIdx))
					{
						return false;
					}
					int nextClose = answer.IndexOf(closeTag, openIdx + openTag.Length, StringComparison.OrdinalIgnoreCase);
					if (nextClose < 0)
					{
						return false;
					}
					int nestedOpen = answer.IndexOf(openTag, openIdx + openTag.Length, StringComparison.OrdinalIgnoreCase);
					if (nestedOpen >= 0 && nestedOpen < nextClose)
					{
						return false;
					}
					pos = nextClose + closeTag.Length;
				}
			}
			return true;
		}

		internal static string BuildIsolatedPreviewDiagnosticPrompt(PreviewFixRequest req)
		{
			if (req == null) return "";
			StringBuilder sb = new StringBuilder();
			if (req.IsAdjustment)
			{
				sb.AppendLine("以下代码在本地预览运行成功，但用户希望按下方要求调整画面或逻辑。请输出**完整可运行的单文件代码**（C# 请务必包含完整 using、class 与 Main 入口；不执行任何文件修改或工具调用）：");
				sb.AppendLine();
				sb.AppendLine("用户调整要求：" + (req.AdjustmentInstruction ?? "").Trim());
				sb.AppendLine();
				sb.Append("```").AppendLine(string.IsNullOrWhiteSpace(req.Language) ? "" : req.Language);
				sb.AppendLine((req.FailedCode ?? "").TrimEnd());
				sb.AppendLine("```");
				return sb.ToString();
			}
			sb.AppendLine("以下代码在本地离线预览运行报错。请严格按以下三部分回答（不要跳过前两部分直接贴代码，且不执行任何文件修改或工具调用）：");
			sb.AppendLine("1. **报错原因**：用通俗中文指出具体行号/符号，说明是代码写法错误还是当前离线沙箱缺少第三方包/外部服务。");
			sb.AppendLine("2. **修改要点**：简明说明改动了什么及原因；若是缺第三方包/外部服务，先说明真实项目中应如何安装依赖。");
			sb.AppendLine("3. **修复方案与完整代码**：严禁原样重复仍会报同一个错的代码；如需在当前离线沙箱直接运行，请改用内置标准库替代演示（或明确说明需安装依赖后运行），C# 请务必包含完整 using、class 与 Main 入口。");
			if (!string.IsNullOrWhiteSpace(req.EnvironmentSummary))
			{
				sb.AppendLine();
				sb.AppendLine("当前运行环境：" + req.EnvironmentSummary.Trim());
			}
			if (!string.IsNullOrWhiteSpace(req.DiagnosticHint))
			{
				sb.AppendLine("环境预判提示：" + req.DiagnosticHint.Trim());
			}
			sb.AppendLine();
			sb.Append("```").AppendLine(string.IsNullOrWhiteSpace(req.Language) ? "" : req.Language);
			sb.AppendLine((req.FailedCode ?? "").TrimEnd());
			sb.AppendLine("```");
			sb.AppendLine();
			sb.AppendLine("错误摘要：");
			sb.AppendLine("```text");
			sb.AppendLine((req.ErrorExcerpt ?? req.Summary ?? "").Trim());
			sb.AppendLine("```");
			return sb.ToString();
		}

		private bool TryAcquirePreviewRunSlot(long runId)
		{
			if (runId <= 0) return false;
			return Interlocked.CompareExchange(ref activePreviewRunId, runId, 0) == 0;
		}

		private void ReleasePreviewRunSlot(long runId)
		{
			if (runId <= 0) return;
			Interlocked.CompareExchange(ref activePreviewRunId, 0, runId);
		}

		private void OpenFormStudio()
		{
			if (IsDisposed) return;
			bool policyAllowsCompile = !string.Equals(Environment.GetEnvironmentVariable("AIDESK_PREVIEW_READONLY"), "1", StringComparison.Ordinal);
			FormStudioForm studio = new FormStudioForm(
				RequestFormDesignAsync,
				TryAcquirePreviewRunSlot,
				ReleasePreviewRunSlot,
				policyAllowsCompile);
			studio.Show(this);
		}

		/// <summary>
		/// 封闭式窗体规格生成/增量修改推理通道：复用本地模型服务，绝不进入主聊天工具分发、知识库或文件写入流程。
		/// </summary>
		private async Task<string> RequestFormDesignAsync(string systemPrompt, string userPrompt, CancellationToken token)
		{
			if (busy)
			{
				throw new InvalidOperationException("主窗口当前正在生成回答，请稍候再试。");
			}
			await llama.EnsureRunningAsync("code", token);
			int effectiveCtx;
			int effectiveMaxOut;
			int budget = GetEffectiveBudget(out effectiveCtx, out effectiveMaxOut);
			List<Dictionary<string, object>> messages = PromptComposer.BuildMessages(
				Enumerable.Empty<StoredMessage>(),
				userPrompt ?? "",
				budget,
				systemPrompt ?? "");
			StringBuilder sb = new StringBuilder();
			int maxOut = Math.Min(effectiveMaxOut, llama.IsCpuMode ? 2560 : 4096);
			await chat.StreamAsync(messages, null, 0.15, delegate(string chunk)
			{
				if (!string.IsNullOrEmpty(chunk)) sb.Append(chunk);
			}, null, token, maxOut);
			return sb.ToString();
		}

		private void OnRunCodePreviewRequested(string language, string code)
		{
			if (IsDisposed || string.IsNullOrWhiteSpace(code))
			{
				return;
			}
			string sourceSessionId = (conversation != null) ? (conversation.Id ?? "") : "";
			bool policyAllowsRun = !string.Equals(Environment.GetEnvironmentVariable("AIDESK_PREVIEW_READONLY"), "1", StringComparison.Ordinal);
			CodePreviewForm previewForm = new CodePreviewForm(
				root,
				language,
				code,
				sourceSessionId,
				HandlePreviewFixRequestAsync,
				TryAcquirePreviewRunSlot,
				ReleasePreviewRunSlot,
				policyAllowsRun);
			previewForm.Show(this);
		}

		private async Task<bool> HandlePreviewFixRequestAsync(PreviewFixRequest req)
		{
			if (IsDisposed || req == null)
			{
				return false;
			}
			string diagPrompt = BuildIsolatedPreviewDiagnosticPrompt(req);
			if (busy)
			{
				DialogResult drBusy = MessageBox.Show(
					this,
					"主窗口当前正在生成回答，为避免覆盖草稿或干扰当前任务，未自动提交。\r\n\r\n是否将本次失败代码与错误摘要复制到剪贴板？",
					"主窗口忙碌",
					MessageBoxButtons.YesNo,
					MessageBoxIcon.Information);
				if (drBusy == DialogResult.Yes)
				{
					try { Clipboard.SetText(diagPrompt); SetStatus("已复制诊断信息到剪贴板"); } catch { }
				}
				return false;
			}

			bool switchedSession = conversation == null || !string.Equals(conversation.Id ?? "", req.SourceConversationId ?? "", StringComparison.Ordinal);
			bool hasDraftOrAttachments = !string.IsNullOrWhiteSpace(input.Text) || attachments.Count > 0;

			if (switchedSession)
			{
				List<StoredConversation> allSessions = ConversationStore.ListSessions(root);
				StoredConversation srcSession = allSessions.Find(delegate(StoredConversation s)
				{
					return string.Equals(s.Id, req.SourceConversationId, StringComparison.Ordinal);
				});
				if (srcSession == null)
				{
					DialogResult drMissing = MessageBox.Show(
						this,
						"原来源会话已不存在，为保护当前会话草稿与附件，不自动发送到当前会话。\r\n\r\n是否将本次诊断信息复制到剪贴板？",
						"来源会话已变更",
						MessageBoxButtons.YesNo,
						MessageBoxIcon.Warning);
					if (drMissing == DialogResult.Yes)
					{
						try { Clipboard.SetText(diagPrompt); SetStatus("已复制诊断信息到剪贴板"); } catch { }
					}
					return false;
				}

				DialogResult drSwitch = MessageBox.Show(
					this,
					"你已切换到其他会话，为避免污染当前会话的草稿或附件，是否切回原来源会话并仅提交本次失败快照进行 AI 分析？\r\n\r\n点击“否”仅复制诊断信息到剪贴板。",
					"确认提交目标会话",
					MessageBoxButtons.YesNoCancel,
					MessageBoxIcon.Question);
				if (drSwitch == DialogResult.Cancel)
				{
					return false;
				}
				if (drSwitch == DialogResult.No)
				{
					try { Clipboard.SetText(diagPrompt); SetStatus("已复制诊断信息到剪贴板"); } catch { }
					return false;
				}
				conversation = srcSession;
				RenderCurrentConversation();
				RefreshSessionSelector(conversation.Id, allSessions);
			}

			string detailLine = req.IsAdjustment
				? ("调整要求：" + (req.AdjustmentInstruction ?? ""))
				: ("错误摘要预览：\r\n" + (req.ErrorExcerpt.Length > 360 ? req.ErrorExcerpt.Substring(0, 360) + "..." : req.ErrorExcerpt));
			string confirmMsg = (req.IsAdjustment
				? "即将向当前来源会话提交代码调整请求（不会覆盖输入框草稿，也不会附带无关文件/项目上下文）：\r\n\r\n"
				: "即将向当前来源会话提交只读诊断请求（不会覆盖输入框草稿，也不会附带无关文件/项目上下文）：\r\n\r\n") +
				(req.CodeModifiedAfterFail ? "[提示] 编辑器代码已在报错后被修改，本次将发送报错当时的失败代码快照。\r\n\r\n" : "") +
				(hasDraftOrAttachments ? "[提示] 检测到当前输入框有草稿或待发送附件，本次提交将原样保留它们。\r\n\r\n" : "") +
				detailLine;
			DialogResult confirm = MessageBox.Show(this, confirmMsg, req.IsAdjustment ? "确认让本地 AI 调整代码" : "确认请本地 AI 分析报错", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
			if (confirm != DialogResult.Yes)
			{
				return false;
			}

			StoredMessage userMessage = new StoredMessage
			{
				Role = "user",
				Content = diagPrompt,
				Attachment = "",
				AttachmentType = "preview_diagnose_only"
			};
			conversation.Messages.Add(userMessage);
			RemoveEmptyStateIfPresent();
			AddBubble(userMessage);
			autoFollowScroll = true;
			ScrollToBottom();
			await RunModelTurnAsync(diagPrompt, false, userMessage, null, true);
			return true;
		}

		private ChatMessageView AddStreamingBubble()
		{
			ChatMessageView chatMessageView = new ChatMessageView(true, "思考中...", ComputeBubbleWidth(), chatFontSize);
			chatMessageView.CopySucceeded += SetStatus;
			chatMessageView.RunCodeRequested += OnRunCodePreviewRequested;
			chatMessageView.HeightChanged += OnBubbleHeightChanged;
			chatMessageView.SetStreamingText("思考中...");
			messageList.Controls.Add(chatMessageView);
			RelayoutMessageList();
			if (autoFollowScroll)
			{
				ScrollToBottom();
			}
			return chatMessageView;
		}

		private void AddErrorBubble(string text)
		{
			RichTextBox value = new RichTextBox
			{
				Text = text,
				ReadOnly = true,
				BorderStyle = BorderStyle.None,
				ScrollBars = RichTextBoxScrollBars.None,
				WordWrap = true,
				DetectUrls = false,
				BackColor = Color.FromArgb(255, 243, 240),
				ForeColor = Color.FromArgb(171, 62, 44),
				Font = new Font("Microsoft YaHei UI", 9.5f),
				Width = Math.Max(180, messageHost.ClientSize.Width - messageHost.Padding.Horizontal - 24),
				Height = 64,
				Margin = new Padding(0, 6, 0, 8)
			};
			messageList.Controls.Add(value);
			RelayoutMessageList();
			ScrollToBottom();
		}

		private static bool IsImageFile(string path)
		{
			string text = Path.GetExtension(path).ToLowerInvariant();
			switch (text)
			{
			default:
				return text == ".webp";
			case ".png":
			case ".jpg":
			case ".jpeg":
			case ".bmp":
			case ".gif":
				return true;
			}
		}

		private void OnStop(object sender, EventArgs e)
		{
			CancellationTokenSource cancellationTokenSource = requestCancellation;
			if (cancellationTokenSource != null)
			{
				cancellationTokenSource.Cancel();
			}
			SetStatus("正在停止回答，模型保持加载");
		}

		private void SetBusy(bool value)
		{
			sendButton.Enabled = !value;
			if (!value)
			{
				UpdateSendState();
			}
			stopButton.Enabled = value && requestCancellation != null;
			captureButton.Enabled = !value;
			attachButton.Enabled = !value;
			projectButton.Enabled = !value;
			newChatButton.Enabled = !value;
			sessionSelector.Enabled = !value;
			clearAttachmentsButton.Enabled = !value;
			removeAttachmentButton.Enabled = !value;
			input.Enabled = !value;
			attachmentEditor.Enabled = !value;
			UpdateRegenerateState();
		}

		private void SetStatus(string text)
		{
			statusLabel.Text = text;
			statusLabel.AccessibleName = text;
		}

		private void ScrollToBottom()
		{
			if (messageHost == null || messageList == null || messageHost.IsDisposed)
			{
				return;
			}
			programmaticScrolling = true;
			try
			{
				messageHost.PerformLayout();
				int contentBottom = messageList.Height + messageHost.Padding.Vertical;
				int maxScroll = Math.Max(0, contentBottom - messageHost.ClientSize.Height);
				if (maxScroll == 0)
				{
					messageHost.AutoScrollPosition = new Point(0, 0);
					Point topOrigin = new Point(messageHost.Padding.Left, messageHost.Padding.Top);
					if (messageList.Location != topOrigin)
					{
						messageList.Location = topOrigin;
					}
				}
				else
				{
					messageHost.AutoScrollPosition = new Point(0, maxScroll);
				}
				if (scrollBottomButton != null)
				{
					scrollBottomButton.Visible = false;
				}
			}
			finally
			{
				programmaticScrolling = false;
			}
		}

		private void RestoreWindowState()
		{
			try
			{
				string path = Path.Combine(root, "data", "window.json");
				if (!File.Exists(path))
				{
					return;
				}
				WindowStateConfig state = new JavaScriptSerializer().Deserialize<WindowStateConfig>(File.ReadAllText(path, Encoding.UTF8));
				if (state == null)
				{
					return;
				}
				if (state.FontSize >= 8f && state.FontSize <= 16f)
				{
					chatFontSize = state.FontSize;
				}
				if (state.Width >= MinimumSize.Width && state.Height >= MinimumSize.Height)
				{
					Rectangle rect = new Rectangle(state.Left, state.Top, state.Width, state.Height);
					bool onScreen = false;
					foreach (Screen scr in Screen.AllScreens)
					{
						if (scr.WorkingArea.IntersectsWith(rect))
						{
							onScreen = true;
							break;
						}
					}
					if (onScreen)
					{
						base.StartPosition = FormStartPosition.Manual;
						base.Bounds = rect;
					}
				}
				if (state.Maximized)
				{
					WindowState = FormWindowState.Maximized;
				}
			}
			catch
			{
			}
		}

		private void SaveWindowState()
		{
			try
			{
				Rectangle bounds = (WindowState == FormWindowState.Normal) ? base.Bounds : base.RestoreBounds;
				WindowStateConfig state = new WindowStateConfig
				{
					Width = bounds.Width,
					Height = bounds.Height,
					Left = bounds.Left,
					Top = bounds.Top,
					Maximized = (WindowState == FormWindowState.Maximized),
					FontSize = chatFontSize
				};
				string dir = Path.Combine(root, "data");
				Directory.CreateDirectory(dir);
				File.WriteAllText(Path.Combine(dir, "window.json"), new JavaScriptSerializer().Serialize(state), Encoding.UTF8);
			}
			catch
			{
			}
		}

		private void UpdateKbButtonLabel()
		{
			if (kbButton != null && knowledgeBase != null)
			{
				kbButton.Text = (knowledgeBase.DocumentCount > 0) ? ("知识库(" + knowledgeBase.DocumentCount + ")") : "知识库";
			}
		}

		private void OnKnowledgeBaseMenu(object sender, EventArgs e)
		{
			ContextMenuStrip menu = new ContextMenuStrip();
			menu.Items.Add("导入文件到知识库 (Word/Excel/PPT/代码/TXT)", null, delegate
			{
				using (OpenFileDialog dlg = new OpenFileDialog())
				{
					dlg.Multiselect = true;
					dlg.Title = "选择要加入本地知识库的文件";
					if (dlg.ShowDialog(this) == DialogResult.OK)
					{
						int totalChunks = 0;
						foreach (string f in dlg.FileNames) totalChunks += knowledgeBase.IndexFile(f);
						UpdateKbButtonLabel();
						SetStatus(string.Format("知识库已入库：{0} 篇文档（共 {1} 个切片，本次新增 {2} 切片）", knowledgeBase.DocumentCount, knowledgeBase.ChunkCount, totalChunks));
					}
				}
			});
			menu.Items.Add("导入整个文件夹到知识库", null, delegate
			{
				using (FolderBrowserDialog dlg = new FolderBrowserDialog())
				{
					dlg.Description = "选择要整夹建索引的资料/项目目录";
					if (dlg.ShowDialog(this) == DialogResult.OK)
					{
						int files;
						int chunksAdded = knowledgeBase.IndexDirectory(dlg.SelectedPath, out files);
						UpdateKbButtonLabel();
						SetStatus(string.Format("知识库整夹导入完成：新增 {0} 篇 / {1} 切片（当前总计 {2} 篇）", files, chunksAdded, knowledgeBase.DocumentCount));
					}
				}
			});
			menu.Items.Add(new ToolStripSeparator());
			menu.Items.Add("查看内置 22 大本地工具箱说明（支持 data\\tools\\ 热插拔插件）", null, delegate
			{
				MessageBox.Show(this, AgentToolbox.DescribeAvailableTools(), "AiDesk 本地工具箱 (v" + Updater.CurrentVersion + ")", MessageBoxButtons.OK, MessageBoxIcon.Information);
			});
			menu.Items.Add("⚡ 一键本机硬件与磁盘体检（0ms 直通）", null, delegate
			{
				ToolBatchOutcome sys = AgentToolbox.ProcessToolCalls(root, "<tool_call>{\"tool\":\"system_info\",\"args\":{}}</tool_call>", null);
				if (sys.Results.Count > 0) MessageBox.Show(this, sys.Results[0].Output, "本机系统体检 (" + sys.Results[0].ElapsedMs + "ms)", MessageBoxButtons.OK, MessageBoxIcon.Information);
			});
			menu.Items.Add("⚡ 一键查看本地待办清单（0ms 直通）", null, delegate
			{
				ToolBatchOutcome td = AgentToolbox.ProcessToolCalls(root, "<tool_call>{\"tool\":\"todo_note\",\"args\":{\"op\":\"list\"}}</tool_call>", null);
				if (td.Results.Count > 0) MessageBox.Show(this, td.Results[0].Output, "本地待办备忘", MessageBoxButtons.OK, MessageBoxIcon.Information);
			});
			menu.Items.Add("📂 打开导出与图表目录", null, delegate
			{
				string expDir = Path.Combine(root, "data", "exports");
				Directory.CreateDirectory(expDir);
				System.Diagnostics.Process.Start("explorer.exe", expDir);
			});
			menu.Items.Add(new ToolStripSeparator());
			menu.Items.Add("管理知识库（查看 / 检索测试 / 单篇删除）", null, delegate
			{
				using (KnowledgeManagerDialog dlg = new KnowledgeManagerDialog(knowledgeBase))
				{
					dlg.ShowDialog(this);
				}
				UpdateKbButtonLabel();
			});
			menu.Items.Add("恢复/更新内置 6 套全语言知识库 (Py/C#/Java/C++/前端/Linux)", null, delegate
			{
				int added = knowledgeBase.SeedBuiltinProgrammingKnowledge(true);
				UpdateKbButtonLabel();
				SetStatus(string.Format("已更新内置 6 套全语言知识库（当前共 {0} 篇 / {1} 个知识卡片，本次刷新 {2} 条）", knowledgeBase.DocumentCount, knowledgeBase.ChunkCount, added));
			});
			menu.Items.Add(new ToolStripSeparator());
			bool hasDraft = (llama != null && llama.HasDraftModel);
			menu.Items.Add(hasDraft ? "已开启 CPU 2倍速投机加速包（点击移除释放 378MB）" : "一键开启 CPU 2倍速无损加速包 (下载 0.6B 仅 378MB)", null, async delegate
			{
				await HandleDraftTurboToggleAsync(true);
			});
			menu.Items.Add(new ToolStripSeparator());
			menu.Items.Add(string.Format("清空知识库（当前 {0} 篇 / {1} 切片）", knowledgeBase.DocumentCount, knowledgeBase.ChunkCount), null, delegate
			{
				knowledgeBase.Clear();
				UpdateKbButtonLabel();
				SetStatus("已清空本地知识库索引");
			});
			menu.Show(kbButton, new Point(0, kbButton.Height));
		}

		private void OnUndoOffice(object sender, EventArgs e)
		{
			string restored;
			if (CodeAgent.HasUndoSnapshot && CodeAgent.UndoLastCodeChange(out restored))
			{
				undoOfficeButton.Enabled = OfficeSuite.HasUndoSnapshot || CodeAgent.HasUndoSnapshot;
				SetStatus("已一键撤销并还原代码快照：" + Path.GetFileName(restored));
				MessageBox.Show("已成功还原修改前的代码文件：\r\n" + restored, "撤销修改", MessageBoxButtons.OK, MessageBoxIcon.Information);
				return;
			}
			if (OfficeSuite.UndoLastModification(out restored))
			{
				undoOfficeButton.Enabled = OfficeSuite.HasUndoSnapshot || CodeAgent.HasUndoSnapshot;
				SetStatus("已一键撤销并还原快照：" + Path.GetFileName(restored));
				MessageBox.Show("已成功还原修改前的快照文件：\r\n" + restored, "撤销修改", MessageBoxButtons.OK, MessageBoxIcon.Information);
			}
			else
			{
				undoOfficeButton.Enabled = false;
				SetStatus("当前没有可撤销的 Office 或代码修改快照");
			}
		}

		private async Task HandleDraftTurboToggleAsync(bool askConfirm)
		{
			if (busy || (llama != null && llama.IsLoading))
			{
				MessageBox.Show(this, "请等待当前模型加载或对话完成后再操作。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
				return;
			}
			if (llama != null && llama.HasDraftModel)
			{
				if (MessageBox.Show(this, "确定移除 0.6B 投机解码加速包（释放 378 MB 空间）并重启引擎吗？", "移除加速包", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
				{
					busy = true;
					SetBusy(true);
					try
					{
						llama.Stop();
						Updater.RemoveDraftSpeculativeModel(root);
						SetStatus("已移除加速包，正在重新加载模型...");
						await llama.EnsureRunningAsync("code", closing.Token);
						SetStatus("就绪 · " + llama.ActiveBackend);
					}
					catch (Exception ex) { SetStatus("重载失败：" + ex.Message); }
					finally { busy = false; SetBusy(false); UpdateSendState(); }
				}
				return;
			}
			if (askConfirm && MessageBox.Show(this, "将从魔搭国内高速节点通过 8 线程并发下载 378 MB 的 Qwen3-0.6B 投机解码加速包。\r\n• 纯 CPU 生成速度可无损提升 1.8x–2.5x\r\n• 若加速包出现任何异常，系统会自动无感退回原本的 4B 模型继续思考，绝不影响正常使用\r\n\r\n是否立即下载并启用？", "CPU 2倍速无损加速包", MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes)
			{
				return;
			}
			busy = true;
			SetBusy(true);
			CancellationTokenSource dlCts = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
			Form progForm = new Form
			{
				Text = "正在下载 CPU 2倍速加速包 (0.6B)",
				FormBorderStyle = FormBorderStyle.FixedDialog,
				StartPosition = FormStartPosition.CenterParent,
				MaximizeBox = false,
				MinimizeBox = false,
				ControlBox = false,
				ClientSize = new Size(S(460), S(132)),
				Font = new Font("Microsoft YaHei UI", 9f),
				BackColor = Color.White
			};
			Label progLabel = new Label
			{
				Text = "正在连接魔搭国内高速节点（8 线程并发加速）...",
				Location = new Point(S(16), S(16)),
				Size = new Size(S(428), S(26)),
				ForeColor = Color.FromArgb(35, 39, 45)
			};
			ProgressBar progBar = new ProgressBar
			{
				Location = new Point(S(16), S(48)),
				Size = new Size(S(428), S(22)),
				Minimum = 0,
				Maximum = 100,
				Style = ProgressBarStyle.Continuous
			};
			Button cancelDlBtn = new Button
			{
				Text = "取消下载",
				Location = new Point(S(348), S(84)),
				Size = new Size(S(96), S(32)),
				FlatStyle = FlatStyle.Flat,
				BackColor = Color.FromArgb(245, 246, 248)
			};
			cancelDlBtn.Click += delegate
			{
				cancelDlBtn.Enabled = false;
				progLabel.Text = "正在取消下载并清理临时文件...";
				try { dlCts.Cancel(); } catch { }
			};
			progForm.Controls.Add(progLabel);
			progForm.Controls.Add(progBar);
			progForm.Controls.Add(cancelDlBtn);
			progForm.Show(this);
			Exception activateErr = null;
			try
			{
				string err = null;
				bool ok = await Task.Run(delegate
				{
					return Updater.DownloadDraftSpeculativeModel(root, delegate(string text, int pct)
					{
						SetStatus(text);
						if (!progForm.IsDisposed)
						{
							try
							{
								progForm.BeginInvoke(new Action(delegate
								{
									if (!progForm.IsDisposed)
									{
										progLabel.Text = text;
										progBar.Value = Math.Max(0, Math.Min(100, pct));
									}
								}));
							}
							catch { }
						}
					}, dlCts.Token, out err);
				});
				try { if (!progForm.IsDisposed) progForm.Close(); } catch { }
				if (!ok)
				{
					SetStatus("就绪 · " + (llama.ActiveBackend ?? "CPU"));
					MessageBox.Show(this, "加速包未完成下载：" + err + "\r\n原有 4B 模型不受任何影响，可继续正常使用。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
					return;
				}
				SetStatus("0.6B 加速包已就绪，正在重启引擎激活 2倍速投机解码...");
				llama.ReenableDraftForSession();
				llama.Stop();
				await llama.EnsureRunningAsync("code", closing.Token);
				SetStatus("就绪 · " + llama.ActiveBackend);
				MessageBox.Show(this, "CPU 2倍速投机加速包已成功激活！当前引擎：" + llama.ActiveBackend, "激活成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
			}
			catch (Exception ex)
			{
				activateErr = ex;
			}
			if (activateErr != null)
			{
				try { if (!progForm.IsDisposed) progForm.Close(); } catch { }
				SetStatus("激活加速包失败，正在自动恢复原生 4B 模型...");
				try
				{
					await llama.FallbackToPureMainModelAsync(closing.Token);
					SetStatus("就绪 · " + llama.ActiveBackend);
				}
				catch { SetStatus("重载失败：" + activateErr.Message); }
			}
			try { if (!progForm.IsDisposed) progForm.Close(); } catch { }
			try { dlCts.Dispose(); } catch { }
			busy = false;
			SetBusy(false);
			UpdateSendState();
		}

		private async void OnCheckUpdate(object sender, EventArgs e)
		{
			// v2.6.0: 若模型正在加载中，绝不弹窗阻塞或中断加载；仅在后台静默检查并在结束后恢复状态栏
			bool modelLoadingNow = (llama != null && llama.IsLoading);
			string prevStatus = (statusLabel != null) ? statusLabel.Text : "";
			updateButton.Enabled = false;
			if (!modelLoadingNow)
			{
				SetStatus("正在检查最新版本（当前 v" + Updater.CurrentVersion + "）...");
			}
			try
			{
				UpdateCheckResult res = await Task.Run(delegate { return Updater.CheckForUpdate(); });
				if (IsDisposed) return;
				if (!string.IsNullOrEmpty(res.Error))
				{
					RestoreStatusAfterUpdateCheck(prevStatus);
					MessageBox.Show(this, res.Error, "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
					return;
				}
				if (!res.HasUpdate)
				{
					RestoreStatusAfterUpdateCheck(prevStatus);
					MessageBox.Show(this, "当前已是最新版本：v" + Updater.CurrentVersion, "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
					return;
				}
				if (llama != null && llama.IsLoading)
				{
					updateButton.Text = "有新版";
					updateButton.BackColor = Color.FromArgb(255, 244, 214);
					updateButton.ForeColor = Color.FromArgb(166, 94, 0);
					MessageBox.Show(
						this,
						string.Format("发现新版本 v{0}（当前 v{1}）。\r\n当前模型正在后台加载，为避免中断加载，请等待状态栏显示“就绪”后再点击右上角“有新版”一键更新。", res.LatestVersion, res.CurrentVersion),
						"发现新版本",
						MessageBoxButtons.OK,
						MessageBoxIcon.Information);
					return;
				}
				DialogResult ask = MessageBox.Show(
					this,
					string.Format("发现新版本 v{0}（当前 v{1}），仅需下载约 200 KB 增量主程序即可 3 秒热更新。\r\n\r\n是否立即更新并自动重启？", res.LatestVersion, res.CurrentVersion),
					"发现新版本",
					MessageBoxButtons.YesNo,
					MessageBoxIcon.Information);
				if (ask == DialogResult.Yes)
				{
					SetStatus("正在下载增量热更新包 v" + res.LatestVersion + "...");
					string err = null;
					string exePath = Assembly.GetExecutingAssembly().Location;
					bool ok = await Task.Run(delegate { return Updater.DownloadAndApplyHotUpdate(res.DownloadUrl, exePath, out err); });
					if (!ok)
					{
						RestoreStatusAfterUpdateCheck(prevStatus);
						MessageBox.Show(this, "热更新失败：" + err, "更新失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
						return;
					}
					Close();
				}
				else
				{
					RestoreStatusAfterUpdateCheck(prevStatus);
				}
			}
			finally
			{
				if (!IsDisposed)
				{
					updateButton.Enabled = true;
				}
			}
		}

		private void RestoreStatusAfterUpdateCheck(string prevStatus)
		{
			if (llama != null && llama.IsHealthy)
			{
				SetStatus("就绪 · " + (llama.ActiveBackend ?? "CPU"));
			}
			else if (llama != null && llama.IsLoading)
			{
				SetStatus("正在加载 " + config.CodeModelName + "...");
			}
			else if (!string.IsNullOrWhiteSpace(prevStatus))
			{
				SetStatus(prevStatus);
			}
		}

		private void OnFormClosing(object sender, FormClosingEventArgs e)
		{
			if (globalHotkeyRegistered)
			{
				try { UnregisterHotKey(Handle, HOTKEY_ID_CAPTURE); } catch { }
				globalHotkeyRegistered = false;
			}
			try { streamTimer.Stop(); } catch { }
			try { CancelWarmup(); } catch { }
			try { SaveWindowState(); } catch { }
			try { ConversationStore.FlushPendingSaves(3000); } catch { }
			try { closing.Cancel(); } catch { }
			try { CancelOcrTasks(); } catch { }
			try { MinerU.Shutdown(); } catch { }
			try { llama.Dispose(); } catch { }
			KillResidualAppProcesses(root);
			if (instanceMutex != null)
			{
				try { instanceMutex.ReleaseMutex(); } catch { }
				try { instanceMutex.Dispose(); } catch { }
				instanceMutex = null;
			}
		}

		private static void KillResidualAppProcesses(string appRoot)
		{
			if (string.IsNullOrWhiteSpace(appRoot))
			{
				return;
			}
			string normalizedRoot = Path.GetFullPath(appRoot).TrimEnd('\\') + "\\";
			string[] names = new string[] { "llama-server", "python", "pythonw", "soffice", "soffice.bin" };
			foreach (string name in names)
			{
				System.Diagnostics.Process[] procs;
				try
				{
					procs = System.Diagnostics.Process.GetProcessesByName(name);
				}
				catch
				{
					continue;
				}
				foreach (System.Diagnostics.Process p in procs)
				{
					try
					{
						string exePath = null;
						try { exePath = p.MainModule != null ? p.MainModule.FileName : null; } catch { }
						if (!string.IsNullOrEmpty(exePath) && exePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
						{
							if (!p.HasExited)
							{
								p.Kill();
								p.WaitForExit(1500);
							}
						}
					}
					catch
					{
					}
					finally
					{
						try { p.Dispose(); } catch { }
					}
				}
			}
		}
	}
}
