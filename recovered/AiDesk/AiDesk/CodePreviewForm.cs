using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AiDesk
{
	/// <summary>
	/// 内置多语言代码效果预览窗（v4.3.1）：
	/// - 全面高 DPI 自适应排版（TextRenderer 动态测宽 + dpiScale），杜绝任何按钮裁切或重叠；
	/// - 支持实时交互式控制台输入（运行中敲内容按回车实时喂给 Console.ReadLine / input() / Scanner）；
	/// - 左侧支持在线微调代码重新运行，右侧自动切换控制台输出 / Python 图表 / HTML 网页渲染；
	/// - 报错支持一键发回主窗让 AI 修复；关闭即彻底回收进程树与沙箱目录。
	/// </summary>
	internal sealed class CodePreviewForm : Form
	{
		private readonly string appRoot;
		private readonly string rawLanguage;
		private readonly Action<string> onSendFixToAi;
		private readonly CodePreviewRunner runner;

		private float dpiScale = 1f;
		private CancellationTokenSource runCts;
		private bool isRunning;
		private CodePreviewResult lastResult;
		private List<string> previewImages = new List<string>();
		private int currentImageIndex;
		private Image currentBitmap;

		private Panel topBar;
		private Label langBadge;
		private Button runButton;
		private Button stopButton;
		private Button openBrowserButton;
		private Button fixWithAiButton;
		private Label statusLabel;

		private TextBox codeEditor;
		private TabControl outputTabs;
		private TabPage consoleTab;
		private TabPage visualTab;
		private RichTextBox consoleBox;
		private WebBrowser webBrowser;
		private Panel imagePanel;
		private PictureBox pictureBox;
		private Panel imageNavBar;
		private Button prevImgBtn;
		private Button nextImgBtn;
		private Label imgIndexLabel;

		private Label stdinTitle;
		private TextBox stdinBox;
		private Button sendStdinButton;

		public CodePreviewForm(string appRoot, string language, string code, Action<string> onSendFixToAi)
		{
			this.appRoot = appRoot ?? "";
			this.rawLanguage = language ?? "";
			this.onSendFixToAi = onSendFixToAi;
			this.runner = new CodePreviewRunner(this.appRoot);

			using (Graphics g = CreateGraphics())
			{
				dpiScale = Math.Max(1f, g.DpiX / 96f);
			}

			PreviewLanguage lang = CodePreviewRunner.NormalizeLanguage(rawLanguage, code);
			PreviewRenderKind kind = CodePreviewRunner.DetectRenderKind(lang, code);

			Text = "代码效果预览 - " + CodePreviewRunner.GetLanguageDisplayName(lang, kind);
			Size = new Size(S(1040), S(680));
			MinimumSize = new Size(S(760), S(500));
			StartPosition = FormStartPosition.CenterParent;
			BackColor = Color.FromArgb(245, 247, 249);
			Font = new Font("Microsoft YaHei UI", 9f);

			BuildUi(lang, kind, code ?? "");
			LayoutTopBar();

			FormClosing += delegate
			{
				CancelActiveRun();
				DisposeCurrentBitmap();
				runner.Dispose();
			};
			Shown += async delegate
			{
				LayoutTopBar();
				await RunPreviewAsync();
			};
		}

		private int S(int px)
		{
			return (int)Math.Round(px * dpiScale);
		}

		private void BuildUi(PreviewLanguage lang, PreviewRenderKind kind, string initialCode)
		{
			Font uiBtnFont = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
			Font uiPlainFont = new Font("Microsoft YaHei UI", 9f);
			int btnH = Math.Max(S(30), TextRenderer.MeasureText("运行预览", uiBtnFont).Height + S(12));
			int topH = btnH + S(16);

			topBar = new Panel
			{
				Dock = DockStyle.Top,
				Height = topH,
				BackColor = Color.White
			};

			langBadge = new Label
			{
				Text = CodePreviewRunner.GetLanguageDisplayName(lang, kind),
				AutoSize = true,
				Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold),
				ForeColor = Color.FromArgb(15, 118, 110)
			};

			runButton = MakeAutoBtn("▶ 运行预览", btnH, uiBtnFont, Color.FromArgb(15, 118, 110), Color.White, async delegate { await RunPreviewAsync(); });
			stopButton = MakeAutoBtn("■ 停止", btnH, uiBtnFont, Color.FromArgb(220, 38, 38), Color.White, delegate { CancelActiveRun(); });
			stopButton.Enabled = false;

			openBrowserButton = MakeAutoBtn("默认浏览器打开", btnH, uiPlainFont, Color.White, Color.FromArgb(40, 50, 55), delegate
			{
				if (lastResult != null && !string.IsNullOrEmpty(lastResult.HtmlFilePath) && File.Exists(lastResult.HtmlFilePath))
				{
					try { Process.Start(new ProcessStartInfo(lastResult.HtmlFilePath) { UseShellExecute = true }); } catch { }
				}
			});
			openBrowserButton.Visible = (lang == PreviewLanguage.Html);

			fixWithAiButton = MakeAutoBtn("报错发给 AI 修复", btnH, uiBtnFont, Color.FromArgb(234, 88, 12), Color.White, OnFixWithAiClicked);
			fixWithAiButton.Enabled = false;
			fixWithAiButton.Visible = (onSendFixToAi != null);

			statusLabel = new Label
			{
				Text = "准备运行...",
				AutoSize = false,
				Height = btnH,
				TextAlign = ContentAlignment.MiddleRight,
				AutoEllipsis = true,
				ForeColor = Color.FromArgb(90, 102, 110),
				Font = uiPlainFont
			};

			topBar.Controls.Add(langBadge);
			topBar.Controls.Add(runButton);
			topBar.Controls.Add(stopButton);
			topBar.Controls.Add(openBrowserButton);
			topBar.Controls.Add(fixWithAiButton);
			topBar.Controls.Add(statusLabel);
			topBar.Resize += delegate { LayoutTopBar(); };

			// 底部实时交互终端输入区 (stdin)
			int labelH = Math.Max(S(22), TextRenderer.MeasureText("交互输入", uiPlainFont).Height + S(4));
			int inputRowH = Math.Max(S(34), TextRenderer.MeasureText("发送输入", uiBtnFont).Height + S(12));
			Panel stdinPanel = new Panel
			{
				Dock = DockStyle.Bottom,
				Height = labelH + inputRowH + S(18),
				BackColor = Color.White,
				Padding = new Padding(S(12), S(6), S(12), S(10))
			};
			stdinTitle = new Label
			{
				Text = "交互终端输入（运行中输入内容按回车实时发送给程序；未运行时填完点“运行预览”）：",
				Dock = DockStyle.Top,
				Height = labelH,
				AutoEllipsis = true,
				ForeColor = Color.FromArgb(75, 88, 96),
				Font = new Font("Microsoft YaHei UI", 8.5f)
			};
			Panel inputRow = new Panel
			{
				Dock = DockStyle.Fill,
				Padding = new Padding(0, S(4), 0, 0)
			};
			sendStdinButton = MakeAutoBtn("发送输入 ↵", inputRowH - S(4), uiBtnFont, Color.FromArgb(37, 99, 235), Color.White, delegate { SubmitInteractiveStdin(); });
			sendStdinButton.Dock = DockStyle.Right;
			Panel inputGap = new Panel { Dock = DockStyle.Right, Width = S(8), BackColor = Color.Transparent };
			stdinBox = new TextBox
			{
				Dock = DockStyle.Fill,
				Font = new Font("Consolas", 10f),
				BorderStyle = BorderStyle.FixedSingle
			};
			stdinBox.KeyDown += delegate(object sender, KeyEventArgs e)
			{
				if (e.KeyCode == Keys.Enter)
				{
					e.SuppressKeyPress = true;
					SubmitInteractiveStdin();
				}
			};
			inputRow.Controls.Add(stdinBox);
			inputRow.Controls.Add(inputGap);
			inputRow.Controls.Add(sendStdinButton);

			stdinPanel.Controls.Add(inputRow);
			stdinPanel.Controls.Add(stdinTitle);

			// 中部左右分栏：左代码编辑，右效果预览
			SplitContainer split = new SplitContainer
			{
				Dock = DockStyle.Fill,
				Orientation = Orientation.Vertical,
				SplitterWidth = S(6),
				BackColor = Color.FromArgb(228, 234, 238)
			};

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
			split.Panel1.Controls.Add(codeEditor);

			outputTabs = new TabControl
			{
				Dock = DockStyle.Fill,
				Font = new Font("Microsoft YaHei UI", 9f)
			};
			consoleTab = new TabPage("控制台输出");
			visualTab = new TabPage("图形 / 网页预览");

			consoleBox = new RichTextBox
			{
				Dock = DockStyle.Fill,
				ReadOnly = true,
				BorderStyle = BorderStyle.None,
				BackColor = Color.FromArgb(20, 24, 28),
				ForeColor = Color.FromArgb(226, 232, 240),
				Font = new Font("Consolas", 10f),
				WordWrap = true
			};
			consoleTab.Controls.Add(consoleBox);

			webBrowser = new WebBrowser
			{
				Dock = DockStyle.Fill,
				AllowWebBrowserDrop = false,
				IsWebBrowserContextMenuEnabled = true,
				ScriptErrorsSuppressed = true,
				Visible = false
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
				Width = S(64),
				Height = btnH,
				TextAlign = ContentAlignment.MiddleCenter
			};
			nextImgBtn = MakeAutoBtn("下一张", btnH, uiPlainFont, Color.White, Color.FromArgb(40, 50, 55), delegate { ShowPreviewImage(currentImageIndex + 1); });
			nextImgBtn.Location = new Point(imgIndexLabel.Right + S(6), S(5));
			imageNavBar.Controls.Add(prevImgBtn);
			imageNavBar.Controls.Add(imgIndexLabel);
			imageNavBar.Controls.Add(nextImgBtn);

			pictureBox = new PictureBox
			{
				Dock = DockStyle.Fill,
				SizeMode = PictureBoxSizeMode.Zoom,
				BackColor = Color.White
			};
			imagePanel.Controls.Add(pictureBox);
			imagePanel.Controls.Add(imageNavBar);

			visualTab.Controls.Add(webBrowser);
			visualTab.Controls.Add(imagePanel);

			outputTabs.TabPages.Add(consoleTab);
			outputTabs.TabPages.Add(visualTab);
			split.Panel2.Controls.Add(outputTabs);

			Controls.Add(split);
			Controls.Add(stdinPanel);
			Controls.Add(topBar);

			Shown += delegate
			{
				try
				{
					split.SplitterDistance = Math.Max(S(280), ClientSize.Width / 2 - S(16));
				}
				catch
				{
				}
			};
		}

		private void LayoutTopBar()
		{
			if (topBar == null || langBadge == null) return;
			int yBtn = Math.Max(S(6), (topBar.ClientSize.Height - runButton.Height) / 2);
			int yBadge = Math.Max(S(6), (topBar.ClientSize.Height - langBadge.Height) / 2);
			int gap = S(8);
			int x = S(12);

			langBadge.Location = new Point(x, yBadge);
			x = langBadge.Right + S(14);

			runButton.Location = new Point(x, yBtn);
			x = runButton.Right + gap;

			stopButton.Location = new Point(x, yBtn);
			x = stopButton.Right + gap;

			if (openBrowserButton.Visible)
			{
				openBrowserButton.Location = new Point(x, yBtn);
				x = openBrowserButton.Right + gap;
			}
			if (fixWithAiButton.Visible)
			{
				fixWithAiButton.Location = new Point(x, yBtn);
				x = fixWithAiButton.Right + gap;
			}
			statusLabel.Location = new Point(x + S(4), yBtn);
			statusLabel.Width = Math.Max(S(80), topBar.ClientSize.Width - statusLabel.Left - S(12));
		}

		private Button MakeAutoBtn(string text, int height, Font font, Color bg, Color fg, EventHandler onClick)
		{
			Size sz = TextRenderer.MeasureText(text, font);
			int w = Math.Max(S(68), sz.Width + S(24));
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

		private void SubmitInteractiveStdin()
		{
			string line = stdinBox.Text ?? "";
			if (isRunning)
			{
				if (runner.SendInputLine(line))
				{
					AppendConsoleText(line + "\r\n", false, Color.FromArgb(96, 211, 148));
					stdinBox.Clear();
					stdinBox.Focus();
				}
			}
			else if (!string.IsNullOrWhiteSpace(line))
			{
				Task unused = RunPreviewAsync();
			}
		}

		private void CancelActiveRun()
		{
			CancellationTokenSource cts = runCts;
			if (cts != null)
			{
				try { cts.Cancel(); } catch { }
			}
			runner.StopCurrentProcess();
		}

		private async Task RunPreviewAsync()
		{
			string currentCode = codeEditor.Text ?? "";
			List<string> risks = CodePreviewRunner.FindRiskyPatterns(currentCode);
			if (risks.Count > 0)
			{
				DialogResult dr = MessageBox.Show(
					this,
					"检测到待预览代码包含以下高危操作：\r\n\r\n- " + string.Join("\r\n- ", risks.ToArray()) + "\r\n\r\n是否仍要在沙箱中运行？",
					"代码预览安全确认",
					MessageBoxButtons.YesNo,
					MessageBoxIcon.Warning);
				if (dr != DialogResult.Yes)
				{
					statusLabel.Text = "已取消运行（含高危操作）";
					return;
				}
			}

			CancelActiveRun();
			runCts = new CancellationTokenSource();
			CancellationToken token = runCts.Token;

			isRunning = true;
			runButton.Enabled = false;
			stopButton.Enabled = true;
			fixWithAiButton.Enabled = false;
			consoleBox.Clear();
			DisposeCurrentBitmap();
			previewImages.Clear();
			webBrowser.Visible = false;
			imagePanel.Visible = false;

			PreviewLanguage lang = CodePreviewRunner.NormalizeLanguage(rawLanguage, currentCode);
			PreviewRenderKind kind = CodePreviewRunner.DetectRenderKind(lang, currentCode);
			langBadge.Text = CodePreviewRunner.GetLanguageDisplayName(lang, kind);
			openBrowserButton.Visible = (lang == PreviewLanguage.Html);
			LayoutTopBar();
			statusLabel.Text = "正在沙箱中运行...";
			if (kind != PreviewRenderKind.Web)
			{
				outputTabs.SelectedTab = consoleTab;
			}

			string presetStdin = stdinBox.Text;
			if (!string.IsNullOrEmpty(presetStdin))
			{
				stdinBox.Clear();
			}

			CodePreviewRequest req = new CodePreviewRequest
			{
				RawLanguage = rawLanguage,
				Code = currentCode,
				StdinText = presetStdin,
				ConsoleTimeoutMs = 15000
			};

			try
			{
				CodePreviewResult res = await runner.RunAsync(req, delegate(string chunk, bool isErr)
				{
					if (!IsDisposed && IsHandleCreated)
					{
						try
						{
							BeginInvoke(new Action(delegate
							{
								AppendConsoleText(chunk, isErr, Color.Empty);
							}));
						}
						catch
						{
						}
					}
				}, token);

				if (IsDisposed) return;
				lastResult = res;

				if (res.RenderKind == PreviewRenderKind.Web && !string.IsNullOrEmpty(res.HtmlFilePath) && File.Exists(res.HtmlFilePath))
				{
					webBrowser.Visible = true;
					imagePanel.Visible = false;
					webBrowser.Navigate(new Uri(res.HtmlFilePath).AbsoluteUri);
					outputTabs.SelectedTab = visualTab;
					AppendConsoleText("已渲染 HTML/SVG 预览：" + res.HtmlFilePath + "\r\n", false, Color.Empty);
				}
				else if (res.ImagePaths != null && res.ImagePaths.Count > 0)
				{
					previewImages = new List<string>(res.ImagePaths);
					webBrowser.Visible = false;
					imagePanel.Visible = true;
					imageNavBar.Visible = (previewImages.Count > 1);
					ShowPreviewImage(0);
					outputTabs.SelectedTab = visualTab;
					AppendConsoleText(string.Format("\r\n[已捕获 {0} 张可视化图像，请查看右侧“图形 / 网页预览”标签页]\r\n", previewImages.Count), false, Color.Empty);
				}
				else if (string.IsNullOrWhiteSpace(consoleBox.Text))
				{
					if (!string.IsNullOrWhiteSpace(res.Stdout)) AppendConsoleText(res.Stdout, false, Color.Empty);
					if (!string.IsNullOrWhiteSpace(res.Stderr)) AppendConsoleText(res.Stderr, true, Color.Empty);
					if (string.IsNullOrWhiteSpace(consoleBox.Text))
					{
						AppendConsoleText(res.Success ? "(程序已正常退出，无控制台输出)\r\n" : (res.Summary + "\r\n"), !res.Success, Color.Empty);
					}
				}

				statusLabel.Text = string.Format("{0} · {1} ms", res.Summary, res.ElapsedMs);
				fixWithAiButton.Enabled = (!res.Success && !res.Cancelled && onSendFixToAi != null);
			}
			catch (OperationCanceledException)
			{
				if (!IsDisposed)
				{
					statusLabel.Text = "已停止运行";
					AppendConsoleText("\r\n[已手动停止运行]\r\n", true, Color.Empty);
				}
			}
			catch (Exception ex)
			{
				if (!IsDisposed)
				{
					statusLabel.Text = "运行异常：" + ex.Message;
					AppendConsoleText("\r\n[异常] " + ex.Message + "\r\n", true, Color.Empty);
				}
			}
			finally
			{
				isRunning = false;
				if (!IsDisposed)
				{
					runButton.Enabled = true;
					stopButton.Enabled = false;
				}
			}
		}

		private void AppendConsoleText(string text, bool isError, Color overrideColor)
		{
			if (IsDisposed || consoleBox.IsDisposed || string.IsNullOrEmpty(text)) return;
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
			consoleBox.ScrollToCaret();
		}

		private void ShowPreviewImage(int idx)
		{
			if (previewImages == null || previewImages.Count == 0) return;
			if (idx < 0) idx = 0;
			if (idx >= previewImages.Count) idx = previewImages.Count - 1;
			currentImageIndex = idx;
			DisposeCurrentBitmap();
			try
			{
				byte[] bytes = File.ReadAllBytes(previewImages[idx]);
				using (MemoryStream ms = new MemoryStream(bytes))
				{
					currentBitmap = Image.FromStream(ms);
				}
				pictureBox.Image = currentBitmap;
			}
			catch
			{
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

		private void OnFixWithAiClicked(object sender, EventArgs e)
		{
			if (onSendFixToAi == null || lastResult == null) return;
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("以下代码在内置预览沙箱中运行报错，请定位出错行根因并给出修复后的完整可运行代码：");
			sb.AppendLine();
			sb.Append("```").AppendLine(string.IsNullOrWhiteSpace(rawLanguage) ? "" : rawLanguage);
			sb.AppendLine((codeEditor.Text ?? "").TrimEnd());
			sb.AppendLine("```");
			sb.AppendLine();
			sb.AppendLine("报错信息：");
			sb.AppendLine("```text");
			string errText = !string.IsNullOrWhiteSpace(lastResult.Stderr) ? lastResult.Stderr : lastResult.Summary;
			if (errText.Length > 2000) errText = errText.Substring(0, 2000) + "\r\n...(已截断)";
			sb.AppendLine(errText.Trim());
			sb.AppendLine("```");
			onSendFixToAi(sb.ToString());
			Close();
		}
	}
}
