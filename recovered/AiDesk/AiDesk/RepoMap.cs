using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AiDesk
{
	/// <summary>
	/// 轻量级多语言代码骨架地图生成器（Repo Map）：
	/// 将几十个文件的项目压缩成紧凑的目录树 + 类/函数签名索引，让 4B 小模型秒懂整套工程结构。
	/// </summary>
	internal static class RepoMap
	{
		private static readonly HashSet<string> CodeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			".cs", ".py", ".js", ".ts", ".jsx", ".tsx", ".java", ".go", ".cpp", ".c", ".h", ".ps1"
		};

		private static readonly string[] IgnoredDirSegments = new string[]
		{
			"\\.git\\", "\\bin\\", "\\obj\\", "\\node_modules\\", "\\__pycache__\\", "\\.venv\\", "\\venv\\", "\\dist\\", "\\build\\"
		};

		private static readonly Regex CsSymbolRegex = new Regex(
			@"^\s*(?:public|private|internal|protected)?\s*(?:static\s+|sealed\s+|abstract\s+|partial\s+|async\s+)*(?:class|interface|struct|enum|[A-Za-z0-9_<>\[\],\.\?]+\s+[A-Za-z_][A-Za-z0-9_]*\s*\([^\)]*\))",
			RegexOptions.Compiled);

		private static readonly Regex PySymbolRegex = new Regex(
			@"^\s*(?:async\s+)?(?:def|class)\s+[A-Za-z_][A-Za-z0-9_]*[^\r\n:]*:",
			RegexOptions.Compiled);

		private static readonly Regex JsSymbolRegex = new Regex(
			@"^\s*(?:export\s+)?(?:default\s+)?(?:async\s+)?(?:class\s+\w+|function\s+\w+\s*\([^\)]*\)|(?:const|let|var)\s+\w+\s*=\s*(?:async\s*)?\([^\)]*\)\s*=>)",
			RegexOptions.Compiled);

		public static string BuildProjectSkeleton(string rootDir, int maxChars, out int scannedFiles)
		{
			scannedFiles = 0;
			if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
			{
				return null;
			}
			string normRoot = Path.GetFullPath(rootDir).TrimEnd('\\') + "\\";
			List<string> files = new List<string>();
			try
			{
				foreach (string f in Directory.GetFiles(normRoot, "*.*", SearchOption.AllDirectories))
				{
					string ext = Path.GetExtension(f) ?? "";
					if (!CodeExtensions.Contains(ext)) continue;
					bool skip = false;
					foreach (string seg in IgnoredDirSegments)
					{
						if (f.IndexOf(seg, StringComparison.OrdinalIgnoreCase) >= 0) { skip = true; break; }
					}
					if (!skip) files.Add(f);
				}
			}
			catch
			{
			}
			files.Sort(StringComparer.OrdinalIgnoreCase);

			StringBuilder sb = new StringBuilder();
			sb.AppendFormat("[项目代码骨架地图 RepoMap：{0}（共 {1} 个源码文件）]\r\n", Path.GetFileName(normRoot.TrimEnd('\\')), files.Count);

			int perFileLimit = Math.Max(3, Math.Min(10, 120 / Math.Max(1, files.Count)));
			foreach (string file in files)
			{
				if (sb.Length >= maxChars - 120)
				{
					sb.AppendLine("...（其余文件已省略，可结合知识库检索具体函数实现）");
					break;
				}
				scannedFiles++;
				string rel = file.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase) ? file.Substring(normRoot.Length) : Path.GetFileName(file);
				string ext = (Path.GetExtension(file) ?? "").ToLowerInvariant();
				List<string> symbols = ExtractSymbols(file, ext, perFileLimit);
				sb.AppendLine("📄 " + rel);
				foreach (string sym in symbols)
				{
					if (sb.Length >= maxChars - 80) break;
					sb.AppendLine("   - " + sym);
				}
			}
			return sb.ToString().Trim();
		}

		private static List<string> ExtractSymbols(string filePath, string ext, int maxSymbols)
		{
			List<string> result = new List<string>();
			try
			{
				string[] lines = File.ReadAllLines(filePath, Encoding.UTF8);
				Regex rx = (ext == ".py") ? PySymbolRegex : ((ext == ".js" || ext == ".ts" || ext == ".jsx" || ext == ".tsx") ? JsSymbolRegex : CsSymbolRegex);
				for (int i = 0; i < lines.Length && result.Count < maxSymbols; i++)
				{
					string line = lines[i];
					if (line.Length > 180 || line.TrimStart().StartsWith("//") || line.TrimStart().StartsWith("#")) continue;
					Match m = rx.Match(line);
					if (m.Success)
					{
						string trimmed = line.Trim();
						if (trimmed.EndsWith("{")) trimmed = trimmed.Substring(0, trimmed.Length - 1).Trim();
						if (trimmed.Length > 100) trimmed = trimmed.Substring(0, 100) + "...";
						result.Add(string.Format("L{0}: {1}", i + 1, trimmed));
					}
				}
			}
			catch
			{
			}
			return result;
		}
	}
}
