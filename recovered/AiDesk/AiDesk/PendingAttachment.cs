using System;
using System.IO;

namespace AiDesk
{
	internal sealed class PendingAttachment
	{
		public string Path { get; set; }

		public string Name { get; set; }

		public bool IsImage { get; set; }

		public string Text { get; set; }

		public string Error { get; set; }

		public bool OcrFailed { get; set; }

		public string DisplayName { get; set; }

		public bool IsDocument
		{
			get
			{
				if (IsImage)
				{
					return true;
				}
				string ext = (System.IO.Path.GetExtension(Path) ?? "").ToLowerInvariant();
				return ext == ".pdf" || ext == ".webp" || OfficeSuite.IsOfficeExtension(ext);
			}
		}

		public bool Ready
		{
			get
			{
				if (string.IsNullOrWhiteSpace(Error))
				{
					return !string.IsNullOrWhiteSpace(Text);
				}
				return false;
			}
		}

		public void SetText(string value)
		{
			Text = value;
			Error = null;
			OcrFailed = false;
		}

		public override string ToString()
		{
			string tag = IsImage ? "[图片] " : (IsDocument ? "[文档] " : "[代码] ");
			return tag + Name + (Ready ? "" : (string.IsNullOrWhiteSpace(Error) ? "（识别中）" : "（失败）"));
		}
	}
}
