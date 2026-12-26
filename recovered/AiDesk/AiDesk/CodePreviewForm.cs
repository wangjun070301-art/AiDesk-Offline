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
	/// 内置多语言代码效果预览窗（v4.3.0）：
	/// 左侧支持在线微调代码，右侧自动切换控制台实时输出 / Python 图表 / HTML 网页渲染，底部支持 stdin 测试输入，
	/// 报错时可一键把代码与精确报错发回主窗让 AI 修复。完全实例级状态管理，关闭即清理进程树与沙箱。
	/// </summary>
	internal sealed class CodePreviewForm : Form
	{
		private readonly string appRoot;
		private readonly string rawLanguage;
		private readonly Action<string> onSendFixToAi;
		private readonly CodePreviewRunner runner;

		private CancellationTokenSource runCts;
		private CodePreviewResult lastResult;
		private List<string> previewImages = new List<string>();
		private int currentImageIndex;
		private Image currentBitmap;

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
		private TextBox stdinBox;

		public CodePreviewForm(string appRoot, string language, string code, Action<string> onSendFixToAi)
		{
			this.appRoot = appRoot ?? "";
			this.rawLanguage = language ?? "";
			this.onSendFixToAi = onSendFixToAi;
			this.runner = new CodePreviewRunner(this.appRoot);

			PreviewLanguage lang = CodePreviewRunner.NormalizeLanguage(rawLanguage, code);
			PreviewRenderKind kind = CodePreviewRunner.DetectRenderKind(lang, code);

			Text = "代码效果预览 - " + CodePreviewRunner.GetLanguageDisplayName(lang, kind);
			Size = new Size(1060, 680);
			MinimumSize = new Size(760, 500);
			StartPosition = FormStartPosition.CenterParent;
			BackColor = Color.FromArgb(245, 247, 249);
			Font = new Font("Microsoft YaHei UI", 9f);

			BuildUi(lang, kind, code ?? "");

			FormClosing += delegate
			{
				CancelActiveRun();
				DisposeCurrentBitmap();
				runner.Dispose();
			};
			Shown += async delegate
			{
				await RunPreviewAsync();
			};
		}

		private void BuildUi(PreviewLanguage lang, PreviewRenderKind kind, string initialCode)
		{
			Panel topBar = new Panel
			{
				Dock = DockStyle.Top,
				Height = 46,
				BackColor = Color.White,
				Padding = new Padding(12, 7, 12, 7)
			};

			langBadge = new Label
			{
				Text = CodePreviewRunner.GetLanguageDisplayName(lang, kind),
				AutoSize = true,
				Location = new Point(12, 13),
				Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold),
				ForeColor = Color.FromArgb(15, 118, 110)
			};

			runButton = MakeBtn("▶ 运行预览", 96, Color.FromArgb(15, 118, 110), Color.White, async delegate { await RunPreviewAsync(); });
			stopButton = MakeBtn("■ 停止", 72, Color.FromArgb(220, 38, 38), Color.White, delegate { CancelActiveRun(); });
			stopButton.Enabled = false;

			openBrowserButton = MakeBtn("默认浏览器打开", 112, Color.White, Color.FromArgb(40, 50, 55), delegate
			{
				if (lastResult != null && !string.IsNullOrEmpty(lastResult.HtmlFilePath) && File.Exists(lastResult.HtmlFilePath))
				{
					try { Process.Start(new ProcessStartInfo(lastResult.HtmlFilePath) { UseShellExecute = true }); } catch { }
				}
			});
			openBrowserButton.Visible = (lang == PreviewLanguage.Html);

			fixWithAiButton = MakeBtn("🔧 报错发给 AI 修复", 136, Color.FromArgb(234, 88, 12), Color.White, OnFixWithAiClicked);
			fixWithAiButton.Enabled = false;
			fixWithAiButton.Visible = (onSendFixToAi != null);

			statusLabel = new Label
			{
				Text = "准备运行...",
				AutoSize = false,
				Height = 28,
				TextAlign = ContentAlignment.MiddleRight,
				ForeColor = Color.FromArgb(90, 102, 110)
			};

			topBar.Controls.Add(langBadge);
			topBar.Controls.Add(runButton);
			topBar.Controls.Add(stopButton);
			topBar.Controls.Add(openBrowserButton);
			topBar.Controls.Add(fixWithAiButton);
			topBar.Controls.Add(statusLabel);

			topBar.Resize += delegate
			{
				int x = langBadge.Right + 14;
				runButton.Location = new Point(x, 8);
				x = runButton.Right + 8;
				stopButton.Location = new Point(x, 8);
				x = stopButton.Right + 8;
				if (openBrowserButton.Visible)
				{
					openBrowserButton.Location = new Point(x, 8);
					x = openBrowserButton.Right + 8;
				}
				if (fixWithAiButton.Visible)
				{
					fixWithAiButton.Location = new Point(x, 8);
					x = fixWithAiButton.Right + 8;
				}
				statusLabel.Location = new Point(x + 8, 9);
				statusLabel.Width = Math.Max(120, topBar.ClientSize.Width - statusLabel.Left - 12);
			};

			// 底部测试输入区 (stdin)
			Panel stdinPanel = new Panel
			{
				Dock = DockStyle.Bottom,
				Height = 68,
				BackColor = Color.White,
				Padding = new Padding(12, 6, 12, 8)
			};
			Label stdinTitle = new Label
			{
				Text = "测试输入 (stdin，选填，多行按顺序喂给 input() / Console.ReadLine() / Scanner，改完后点“运行预览”)：",
				Dock = DockStyle.Top,
				Height = 20,
				ForeColor = Color.FromArgb(80, 92, 100),
				Font = new Font("Microsoft YaHei UI", 8.5f)
			};
			stdinBox = new TextBox
			{
				Dock = DockStyle.Fill,
				Multiline = true,
				ScrollBars = ScrollBars.Vertical,
				Font = new Font("Consolas", 9.5f),
				BorderStyle = BorderStyle.FixedSingle
			};
			stdinPanel.Controls.Add(stdinBox);
			stdinPanel.Controls.Add(stdinTitle);

			// 中部左右分栏：左代码编辑，右效果预览
			SplitContainer split = new SplitContainer
			{
				Dock = DockStyle.Fill,
				Orientation = Orientation.Vertical,
				SplitterWidth = 6,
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
				Height = 36,
				BackColor = Color.FromArgb(245, 247, 250),
				Visible = false
			};
			prevImgBtn = MakeBtn("上一张", 68, Color.White, Color.FromArgb(40, 50, 55), delegate { ShowPreviewImage(currentImageIndex - 1); });
			prevImgBtn.Location = new Point(8, 4);
			imgIndexLabel = new Label
			{
				Text = "1 / 1",
				Location = new Point(82, 8),
				Width = 70,
				TextAlign = ContentAlignment.MiddleCenter
			};
			nextImgBtn = MakeBtn("下一张", 68, Color.White, Color.FromArgb(40, 50, 55), delegate { ShowPreviewImage(currentImageIndex + 1); });
			nextImgBtn.Location = new Point(158, 4);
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
					split.SplitterDistance = Math.Max(300, ClientSize.Width / 2 - 20);
				}
				catch
				{
				}
			};
		}

		private static Button MakeBtn(string text, int width, Color bg, Color fg, EventHandler onClick)
		{
			Button b = new Button
			{
				Text = text,
				Width = width,
				Height = 30,
				FlatStyle = FlatStyle.Flat,
				BackColor = bg,
				ForeColor = fg,
				Cursor = Cursors.Hand,
				Font = new Font("Microsoft YaHei UI", 8.5f, bg == Color.White ? FontStyle.Regular : FontStyle.Bold)
			};
			b.FlatAppearance.BorderColor = (bg == Color.White) ? Color.FromArgb(203, 213, 225) : bg;
			b.Click += onClick;
			return b;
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
			statusLabel.Text = "正在沙箱中运行...";
			if (kind != PreviewRenderKind.Web)
			{
				outputTabs.SelectedTab = consoleTab;
			}

			CodePreviewRequest req = new CodePreviewRequest
			{
				RawLanguage = rawLanguage,
				Code = currentCode,
				StdinText = stdinBox.Text,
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
								AppendConsoleText(chunk, isErr);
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
					AppendConsoleText("已渲染 HTML/SVG 预览：" + res.HtmlFilePath + "\r\n", false);
				}
				else if (res.ImagePaths != null && res.ImagePaths.Count > 0)
				{
					previewImages = new List<string>(res.ImagePaths);
					webBrowser.Visible = false;
					imagePanel.Visible = true;
					imageNavBar.Visible = (previewImages.Count > 1);
					ShowPreviewImage(0);
					outputTabs.SelectedTab = visualTab;
					AppendConsoleText(string.Format("\r\n[已捕获 {0} 张可视化图像，请查看右侧“图形 / 网页预览”标签页]\r\n", previewImages.Count), false);
				}
				else if (string.IsNullOrWhiteSpace(consoleBox.Text))
				{
					if (!string.IsNullOrWhiteSpace(res.Stdout)) AppendConsoleText(res.Stdout, false);
					if (!string.IsNullOrWhiteSpace(res.Stderr)) AppendConsoleText(res.Stderr, true);
					if (string.IsNullOrWhiteSpace(consoleBox.Text))
					{
						AppendConsoleText(res.Success ? "(程序已正常退出，无控制台输出)\r\n" : (res.Summary + "\r\n"), !res.Success);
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
					AppendConsoleText("\r\n[已手动停止运行]\r\n", true);
				}
			}
			catch (Exception ex)
			{
				if (!IsDisposed)
				{
					statusLabel.Text = "运行异常：" + ex.Message;
					AppendConsoleText("\r\n[异常] " + ex.Message + "\r\n", true);
				}
			}
			finally
			{
				if (!IsDisposed)
				{
					runButton.Enabled = true;
					stopButton.Enabled = false;
				}
			}
		}

		private void AppendConsoleText(string text, bool isError)
		{
			if (IsDisposed || consoleBox.IsDisposed || string.IsNullOrEmpty(text)) return;
			consoleBox.SelectionStart = consoleBox.TextLength;
			consoleBox.SelectionLength = 0;
			consoleBox.SelectionColor = isError ? Color.FromArgb(248, 113, 113) : Color.FromArgb(226, 232, 240);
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
