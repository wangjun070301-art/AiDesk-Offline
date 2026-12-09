using System;
using System.Collections.Generic;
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
		private static readonly string[] PasteableExtensions = new string[]
		{
			".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp",
			".pdf", ".docx", ".doc", ".xlsx", ".xls", ".pptx", ".ppt",
			".csv", ".txt", ".md", ".py", ".cs", ".java", ".js", ".ts",
			".c", ".h", ".cpp", ".hpp", ".html", ".css", ".json", ".xml", ".yaml", ".yml", ".sql", ".go", ".rs"
		};

		public static List<string> SaveAllIfPresent(string root)
		{
			List<string> results = new List<string>();
			string dir = Path.Combine(root, "data", "clipboard");
			Directory.CreateDirectory(dir);
			if (Clipboard.ContainsFileDropList())
			{
				StringEnumerator enumerator = Clipboard.GetFileDropList().GetEnumerator();
				try
				{
					while (enumerator.MoveNext())
					{
						string current = enumerator.Current;
						if (File.Exists(current))
						{
							string ext = (Path.GetExtension(current) ?? "").ToLowerInvariant();
							if (PasteableExtensions.Contains(ext))
							{
								results.Add(current);
							}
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
				if (results.Count > 0)
				{
					return results;
				}
			}
			if (!Clipboard.ContainsImage())
			{
				return results;
			}
			string path = Path.Combine(dir, "paste-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".png");
			using (Image image = Clipboard.GetImage())
			{
				if (image != null)
				{
					image.Save(path, ImageFormat.Png);
					results.Add(path);
				}
			}
			return results;
		}

		public static string SaveIfPresent(string root)
		{
			List<string> all = SaveAllIfPresent(root);
			return all.Count > 0 ? all[0] : null;
		}
	}
}
