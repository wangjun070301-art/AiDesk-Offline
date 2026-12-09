using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace AiDesk
{
	internal sealed class ScreenCaptureForm : Form
	{
		private readonly Rectangle virtualBounds;
		private readonly Bitmap screenBitmap;
		private Point startPoint;
		private Rectangle selection;
		private bool dragging;

		public string CapturedPath { get; private set; }

		public ScreenCaptureForm()
		{
			virtualBounds = SystemInformation.VirtualScreen;
			screenBitmap = new Bitmap(virtualBounds.Width, virtualBounds.Height, PixelFormat.Format32bppArgb);
			using (Graphics g = Graphics.FromImage(screenBitmap))
			{
				g.CopyFromScreen(virtualBounds.Left, virtualBounds.Top, 0, 0, virtualBounds.Size, CopyPixelOperation.SourceCopy);
			}
			FormBorderStyle = FormBorderStyle.None;
			StartPosition = FormStartPosition.Manual;
			Bounds = virtualBounds;
			TopMost = true;
			ShowInTaskbar = false;
			DoubleBuffered = true;
			Cursor = Cursors.Cross;
			KeyPreview = true;
		}

		protected override void OnKeyDown(KeyEventArgs e)
		{
			if (e.KeyCode == Keys.Escape)
			{
				DialogResult = DialogResult.Cancel;
				Close();
				return;
			}
			base.OnKeyDown(e);
		}

		protected override void OnMouseDown(MouseEventArgs e)
		{
			if (e.Button == MouseButtons.Right)
			{
				DialogResult = DialogResult.Cancel;
				Close();
				return;
			}
			if (e.Button == MouseButtons.Left)
			{
				dragging = true;
				startPoint = e.Location;
				selection = new Rectangle(e.Location, Size.Empty);
				Invalidate();
			}
		}

		protected override void OnMouseMove(MouseEventArgs e)
		{
			if (dragging)
			{
				int x = Math.Min(startPoint.X, e.X);
				int y = Math.Min(startPoint.Y, e.Y);
				int w = Math.Abs(e.X - startPoint.X);
				int h = Math.Abs(e.Y - startPoint.Y);
				selection = new Rectangle(x, y, w, h);
				Invalidate();
			}
		}

		protected override void OnMouseUp(MouseEventArgs e)
		{
			if (!dragging || e.Button != MouseButtons.Left)
			{
				return;
			}
			dragging = false;
			if (selection.Width < 12 || selection.Height < 12)
			{
				selection = Rectangle.Empty;
				Invalidate();
				return;
			}
			using (Bitmap crop = new Bitmap(selection.Width, selection.Height, PixelFormat.Format32bppArgb))
			{
				using (Graphics g = Graphics.FromImage(crop))
				{
					g.DrawImage(screenBitmap, new Rectangle(0, 0, selection.Width, selection.Height), selection, GraphicsUnit.Pixel);
				}
				string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "clipboard");
				Directory.CreateDirectory(dir);
				string file = Path.Combine(dir, "capture-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 4) + ".png");
				crop.Save(file, ImageFormat.Png);
				CapturedPath = file;
			}
			DialogResult = DialogResult.OK;
			Close();
		}

		protected override void OnPaint(PaintEventArgs e)
		{
			e.Graphics.DrawImageUnscaled(screenBitmap, 0, 0);
			using (SolidBrush dim = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
			{
				e.Graphics.FillRectangle(dim, ClientRectangle);
			}
			if (selection.Width > 0 && selection.Height > 0)
			{
				e.Graphics.DrawImage(screenBitmap, selection, selection, GraphicsUnit.Pixel);
				using (Pen pen = new Pen(Color.FromArgb(36, 130, 246), 2f))
				{
					e.Graphics.DrawRectangle(pen, selection);
				}
				string info = selection.Width + " × " + selection.Height + "  (松开识别 · ESC 取消)";
				using (Font f = new Font("Microsoft YaHei UI", 9f))
				using (SolidBrush bg = new SolidBrush(Color.FromArgb(200, 20, 24, 32)))
				{
					SizeF sz = e.Graphics.MeasureString(info, f);
					int ty = Math.Max(4, selection.Top - (int)sz.Height - 10);
					e.Graphics.FillRectangle(bg, selection.Left, ty, sz.Width + 12, sz.Height + 6);
					e.Graphics.DrawString(info, f, Brushes.White, selection.Left + 6, ty + 3);
				}
			}
			else
			{
				string hint = "拖拽框选要识别的题目或代码区域（右键或 ESC 取消）";
				using (Font f = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold))
				using (SolidBrush bg = new SolidBrush(Color.FromArgb(200, 20, 24, 32)))
				{
					SizeF sz = e.Graphics.MeasureString(hint, f);
					float x = (Width - sz.Width) / 2f;
					e.Graphics.FillRectangle(bg, x - 16, 24, sz.Width + 32, sz.Height + 14);
					e.Graphics.DrawString(hint, f, Brushes.White, x, 31);
				}
			}
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing && screenBitmap != null)
			{
				screenBitmap.Dispose();
			}
			base.Dispose(disposing);
		}
	}
}
