using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace AiDesk
{
	internal sealed class AppConfig
	{
		public string PackageName { get; set; }

		public string CodeModel { get; set; }

		public string CodeModelName { get; set; }

		public string VisionModel { get; set; }

		public string VisionModelName { get; set; }

		public string Mmproj { get; set; }

		public string OcrExe { get; set; }

		public string Tessdata { get; set; }

		public int ContextSize { get; set; }

		public int Threads { get; set; }

		public int Port { get; set; }

		public int MaxTokens { get; set; }

		public bool HasVision
		{
			get
			{
				if (!string.IsNullOrWhiteSpace(VisionModel))
				{
					return !string.IsNullOrWhiteSpace(Mmproj);
				}
				return false;
			}
		}

		public bool HasOcr
		{
			get
			{
				if (!string.IsNullOrWhiteSpace(OcrExe))
				{
					return !string.IsNullOrWhiteSpace(Tessdata);
				}
				return false;
			}
		}

		public static AppConfig Load(string root)
		{
			string text = Path.Combine(root, "config.json");
			if (!File.Exists(text))
			{
				throw new FileNotFoundException("缺少配置文件 config.json：" + text, text);
			}
			AppConfig appConfig = new JavaScriptSerializer().Deserialize<AppConfig>(File.ReadAllText(text));
			if (appConfig == null)
			{
				throw new InvalidDataException("配置文件内容无效。");
			}
			appConfig.PackageName = (string.IsNullOrWhiteSpace(appConfig.PackageName) ? "离线 AI 助手" : appConfig.PackageName);
			appConfig.CodeModelName = (string.IsNullOrWhiteSpace(appConfig.CodeModelName) ? "代码模型" : appConfig.CodeModelName);
			appConfig.VisionModelName = (string.IsNullOrWhiteSpace(appConfig.VisionModelName) ? "图片模型" : appConfig.VisionModelName);
			appConfig.ContextSize = ((appConfig.ContextSize <= 0) ? 8192 : appConfig.ContextSize);
			appConfig.Threads = ((appConfig.Threads <= 0) ? Math.Max(1, Math.Min(8, Environment.ProcessorCount)) : appConfig.Threads);
			appConfig.Port = ((appConfig.Port <= 0) ? 18080 : appConfig.Port);
			appConfig.MaxTokens = ((appConfig.MaxTokens <= 0) ? 2048 : Math.Min(8192, appConfig.MaxTokens));
			return appConfig;
		}

		public IEnumerable<string> RequiredFiles()
		{
			yield return CodeModel;
			if (HasVision)
			{
				yield return VisionModel;
				yield return Mmproj;
			}
		}
	}
}
