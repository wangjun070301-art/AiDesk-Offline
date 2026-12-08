using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AiDesk
{
	internal static class InputFiles
	{
		private const int MaxCharacters = 20000;

		public static string ReadTextFile(string path)
		{
			if (new FileInfo(path).Length > 2097152)
			{
				throw new InvalidOperationException("文件超过 2MB，请截取需要分析的部分。");
			}
			string text;
			using (StreamReader streamReader = new StreamReader(path, Encoding.UTF8, true))
			{
				text = streamReader.ReadToEnd();
			}
			if (text.Length > 20000)
			{
				text = text.Substring(0, 20000) + "\r\n\r\n[文件过长，已截取前 " + 20000 + " 个字符]";
			}
			return text;
		}

		public static string RunOcr(string ocrExe, string tessdata, string imagePath, string root, CancellationToken token)
		{
			if (!File.Exists(ocrExe))
			{
				throw new FileNotFoundException("缺少 OCR 程序。", ocrExe);
			}
			if (!File.Exists(imagePath))
			{
				throw new FileNotFoundException("图片不存在。", imagePath);
			}
			string text = Path.Combine(root, "data", "ocr-" + Guid.NewGuid().ToString("N"));
			ProcessStartInfo processStartInfo = new ProcessStartInfo();
			processStartInfo.FileName = ocrExe;
			processStartInfo.Arguments = "\"" + imagePath + "\" \"" + text + "\" -l chi_sim+eng --psm 11 --tessdata-dir \"" + tessdata + "\"";
			processStartInfo.WorkingDirectory = Path.GetDirectoryName(ocrExe);
			processStartInfo.UseShellExecute = false;
			processStartInfo.CreateNoWindow = true;
			processStartInfo.RedirectStandardOutput = true;
			processStartInfo.RedirectStandardError = true;
			ProcessStartInfo startInfo = processStartInfo;
			Process process = Process.Start(startInfo);
			try
			{
				if (process == null)
				{
					throw new InvalidOperationException("OCR 程序启动失败。");
				}
				Task<string> task = process.StandardError.ReadToEndAsync();
				Task<string> task2 = process.StandardOutput.ReadToEndAsync();
				using (token.Register(delegate
				{
					try
					{
						if (!process.HasExited)
						{
							process.Kill();
						}
					}
					catch
					{
					}
				}))
				{
					if (!process.WaitForExit(60000))
					{
						process.Kill();
						process.WaitForExit();
						throw new TimeoutException("OCR 处理超过 60 秒，请缩小截图后重试。");
					}
				}
				token.ThrowIfCancellationRequested();
				if (process.ExitCode != 0)
				{
					throw new InvalidOperationException("OCR 识别失败：" + task.Result.Trim());
				}
				task2.GetAwaiter().GetResult();
			}
			finally
			{
				if (process != null)
				{
					((IDisposable)process).Dispose();
				}
			}
			string path = text + ".txt";
			try
			{
				string obj = (File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Trim() : "");
				if (string.IsNullOrWhiteSpace(obj))
				{
					throw new InvalidOperationException("没有识别到文字，请换一张更清晰的截图。");
				}
				return obj;
			}
			finally
			{
				if (File.Exists(path))
				{
					File.Delete(path);
				}
			}
		}
	}
}
