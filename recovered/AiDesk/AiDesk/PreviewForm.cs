using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AiDesk
{
	internal sealed class PreviewForm : Form
	{
		private readonly string root;
		private readonly string filePath;
		private readonly CancellationTokenSource cts = new CancellationTokenSource();

		private Label titleLabel;
		private Label pageLabel;
		private Button prevButton;
		private Button nextButton;
		private Button hdRenderButton;
		private Button openExternalButton;
		private Button openFolderButton;
		private Panel contentHost;
		private PictureBox pictureBox;
		private WebBrowser webBrowser;

		private List<string> pageImages = new List<string>();
		private int currentPageIndex;
		private string renderTempDir;
		private Image loadedImage;

		public PreviewForm(string root, string filePath)
		{
			this.root = root;
			this.filePath = filePath;
			Text = "文件预览 - " + Path.GetFileName(filePath);
			Size = new Size(940, 680);
			MinimumSize = new Size(680, 480);
			StartPosition = FormStartPosition.CenterParent;
			BackColor = Color.FromArgb(245, 246, 248);
			Font = new Font("Microsoft YaHei UI", 9f);

			BuildUi();
			FormClosing += delegate
			{
				cts.Cancel();
				DisposeImage();
				if (!string.IsNullOrEmpty(renderTempDir) && Directory.Exists(renderTempDir))
				{
					try { Directory.Delete(renderTempDir, true); } catch { }
				}
			};
			Shown += async delegate { await LoadPreviewAsync(); };
		}

		private void BuildUi()
		{
			Panel topBar = new Panel
			{
				Dock = DockStyle.Top,
				Height = 44,
				BackColor = Color.White,
				Padding = new Padding(12, 6, 12, 6)
			};

			titleLabel = new Label
			{
				Text = Path.GetFileName(filePath),
				AutoSize = false,
				Width = 280,
				Height = 30,
				Location = new Point(12, 7),
				TextAlign = ContentAlignment.MiddleLeft,
				AutoEllipsis = true,
				Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold),
				ForeColor = Color.FromArgb(35, 39, 45)
			};

			prevButton = MakeBtn("上一页", 64, delegate { ShowPage(currentPageIndex - 1); });
			pageLabel = new Label
			{
				Text = "",
				Width = 78,
				Height = 30,
				TextAlign = ContentAlignment.MiddleCenter,
				ForeColor = Color.FromArgb(90, 98, 110)
			};
			nextButton = MakeBtn("下一页", 64, delegate { ShowPage(currentPageIndex + 1); });
			prevButton.Visible = false;
			pageLabel.Visible = false;
			nextButton.Visible = false;

			hdRenderButton = MakeBtn("高清排版渲染", 104, async delegate { await RenderHdPagesAsync(); });
			openExternalButton = MakeBtn("默认程序打开", 102, delegate
			{
				try { Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true }); } catch { }
			});
			openFolderButton = MakeBtn("打开目录", 78, delegate
			{
				try { Process.Start("explorer.exe", "/select,\"" + filePath + "\""); } catch { }
			});

			topBar.Controls.Add(titleLabel);
			topBar.Controls.Add(prevButton);
			topBar.Controls.Add(pageLabel);
			topBar.Controls.Add(nextButton);
			topBar.Controls.Add(hdRenderButton);
			topBar.Controls.Add(openExternalButton);
			topBar.Controls.Add(openFolderButton);

			topBar.Resize += delegate
			{
				int right = topBar.ClientSize.Width - 12;
				openFolderButton.Location = new Point(right - openFolderButton.Width, 6);
				right = openFolderButton.Left - 6;
				openExternalButton.Location = new Point(right - openExternalButton.Width, 6);
				right = openExternalButton.Left - 6;
				hdRenderButton.Location = new Point(right - hdRenderButton.Width, 6);
				right = hdRenderButton.Left - 10;
				nextButton.Location = new Point(right - nextButton.Width, 6);
				pageLabel.Location = new Point(nextButton.Left - pageLabel.Width - 2, 7);
				prevButton.Location = new Point(pageLabel.Left - prevButton.Width - 2, 6);
				titleLabel.Width = Math.Max(120, (prevButton.Visible ? prevButton.Left : hdRenderButton.Left) - 20);
			};

			contentHost = new Panel
			{
				Dock = DockStyle.Fill,
				BackColor = Color.FromArgb(242, 244, 248),
				AutoScroll = true
			};

			pictureBox = new PictureBox
			{
				Dock = DockStyle.Fill,
				SizeMode = PictureBoxSizeMode.Zoom,
				BackColor = Color.FromArgb(242, 244, 248),
				Visible = false
			};

			webBrowser = new WebBrowser
			{
				Dock = DockStyle.Fill,
				AllowWebBrowserDrop = false,
				IsWebBrowserContextMenuEnabled = true,
				ScriptErrorsSuppressed = true,
				Visible = false
			};

			contentHost.Controls.Add(pictureBox);
			contentHost.Controls.Add(webBrowser);

			Controls.Add(contentHost);
			Controls.Add(topBar);
		}

		private static Button MakeBtn(string text, int w, EventHandler onClick)
		{
			Button b = new Button
			{
				Text = text,
				Width = w,
				Height = 30,
				FlatStyle = FlatStyle.Flat,
				BackColor = Color.White,
				ForeColor = Color.FromArgb(35, 39, 45),
				Cursor = Cursors.Hand
			};
			b.FlatAppearance.BorderColor = Color.FromArgb(220, 224, 232);
			b.Click += onClick;
			return b;
		}

		private async Task LoadPreviewAsync()
		{
			string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
			if (IsImageExt(ext))
			{
				hdRenderButton.Visible = false;
				ShowSingleImage(filePath);
				return;
			}
			if (ext == ".pdf")
			{
				hdRenderButton.Visible = false;
				await RenderHdPagesAsync();
				return;
			}

			// Word / Excel / PPT / 代码：先秒开结构化 HTML 预览，同时允许点击“高清排版渲染”
			hdRenderButton.Visible = OfficeSuite.IsOfficeExtension(ext);
			try
			{
				string html = OfficeSuite.BuildHtmlPreview(filePath);
				pictureBox.Visible = false;
				webBrowser.Visible = true;
				webBrowser.DocumentText = html;
			}
			catch (Exception ex)
			{
				MessageBox.Show("预览加载失败：" + ex.Message, "文件预览", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}

		private async Task RenderHdPagesAsync()
		{
			hdRenderButton.Enabled = false;
			hdRenderButton.Text = "渲染中...";
			try
			{
				renderTempDir = Path.Combine(Path.GetTempPath(), "aidesk-preview-" + Guid.NewGuid().ToString("N"));
				List<string> pages = await Task.Run(() => OfficeSuite.RenderDocumentPagesToPng(root, filePath, renderTempDir, cts.Token), cts.Token);
				if (pages == null || pages.Count == 0)
				{
					throw new InvalidOperationException("未能渲染出页面图像。");
				}
				pageImages = pages;
				webBrowser.Visible = false;
				pictureBox.Visible = true;
				prevButton.Visible = pageImages.Count > 1;
				pageLabel.Visible = pageImages.Count > 1;
				nextButton.Visible = pageImages.Count > 1;
				ShowPage(0);
				hdRenderButton.Text = "已高清渲染";
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception ex)
			{
				hdRenderButton.Enabled = true;
				hdRenderButton.Text = "高清排版渲染";
				MessageBox.Show("高清渲染失败：" + ex.Message, "文件预览", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}

		private void ShowPage(int index)
		{
			if (pageImages == null || pageImages.Count == 0) return;
			currentPageIndex = Math.Max(0, Math.Min(pageImages.Count - 1, index));
			ShowSingleImage(pageImages[currentPageIndex]);
			pageLabel.Text = (currentPageIndex + 1) + " / " + pageImages.Count;
			prevButton.Enabled = currentPageIndex > 0;
			nextButton.Enabled = currentPageIndex < pageImages.Count - 1;
		}

		private void ShowSingleImage(string imgPath)
		{
			DisposeImage();
			using (FileStream fs = new FileStream(imgPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
			using (Image temp = Image.FromStream(fs))
			{
				loadedImage = new Bitmap(temp);
			}
			webBrowser.Visible = false;
			pictureBox.Visible = true;
			pictureBox.Image = loadedImage;
		}

		private void DisposeImage()
		{
			if (pictureBox != null) pictureBox.Image = null;
			if (loadedImage != null)
			{
				loadedImage.Dispose();
				loadedImage = null;
			}
		}

		private static bool IsImageExt(string ext)
		{
			return ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp" || ext == ".gif" || ext == ".webp";
		}
	}
}
