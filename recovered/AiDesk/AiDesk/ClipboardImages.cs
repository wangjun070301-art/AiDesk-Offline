using System;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace AiDesk
{
	internal static class ClipboardImages
	{
		public static string SaveIfPresent(string root)
		{
			string text = Path.Combine(root, "data", "clipboard");
			Directory.CreateDirectory(text);
			if (!Clipboard.ContainsImage() && Clipboard.ContainsFileDropList())
			{
				StringEnumerator enumerator = Clipboard.GetFileDropList().GetEnumerator();
				try
				{
					while (enumerator.MoveNext())
					{
						string current = enumerator.Current;
						if (File.Exists(current) && new string[6] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" }.Contains(Path.GetExtension(current).ToLowerInvariant()))
						{
							return current;
						}
					}
				}
				finally
				{
					IDisposable disposable = enumerator as IDisposable;
					if (disposable != null)
					{
						disposable.Dispose();
					}
				}
			}
			if (!Clipboard.ContainsImage())
			{
				return null;
			}
			string text2 = Path.Combine(text, "paste-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".png");
			using (Image image = Clipboard.GetImage())
			{
				if (image == null)
				{
					return null;
				}
				image.Save(text2, ImageFormat.Png);
				return text2;
			}
		}
	}
}
