using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace AiDesk
{
	internal sealed class KbChunk
	{
		public string Source;
		public int ChunkIndex;
		public string Text;
	}

	internal sealed class KbHit
	{
		public KbChunk Chunk;
		public double Score;
	}

	/// <summary>
	/// 100% 离线轻量级混合 RAG 知识库引擎：BM25 词项检索 + CJK 双字切片 TF-IDF + RRF 倒数排名融合。
	/// 零外部依赖，百万字级索引毫秒级召回。
	/// </summary>
	internal sealed class KnowledgeBase
	{
		private const int ChunkSize = 620;
		private const int ChunkOverlap = 110;
		private readonly string indexPath;
		private readonly List<KbChunk> chunks = new List<KbChunk>();
		private readonly HashSet<string> indexedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		// 内存倒排索引缓存
		private readonly Dictionary<string, Dictionary<int, int>> wordPostings = new Dictionary<string, Dictionary<int, int>>(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<string, Dictionary<int, int>> bigramPostings = new Dictionary<string, Dictionary<int, int>>(StringComparer.OrdinalIgnoreCase);
		private readonly List<int> chunkWordLengths = new List<int>();
		private double avgWordLen = 1.0;

		public int DocumentCount { get { return indexedSources.Count; } }
		public int ChunkCount { get { return chunks.Count; } }

		public KnowledgeBase(string appRoot)
		{
			string kbDir = Path.Combine(appRoot, "data", "kb");
			Directory.CreateDirectory(kbDir);
			indexPath = Path.Combine(kbDir, "index.json");
			Load();
		}

		public int IndexText(string sourceName, string text)
		{
			if (string.IsNullOrWhiteSpace(sourceName) || string.IsNullOrWhiteSpace(text))
			{
				return 0;
			}
			string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
			if (normalized.Length == 0)
			{
				return 0;
			}

			// 移除同名旧文档切片，支持重复导入更新
			if (indexedSources.Contains(sourceName))
			{
				chunks.RemoveAll(delegate(KbChunk c) { return string.Equals(c.Source, sourceName, StringComparison.OrdinalIgnoreCase); });
			}

			int added = 0;
			int pos = 0;
			int idx = 0;
			while (pos < normalized.Length)
			{
				int len = Math.Min(ChunkSize, normalized.Length - pos);
				if (pos + len < normalized.Length)
				{
					int breakAt = normalized.LastIndexOf('\n', pos + len - 1, Math.Min(160, len));
					if (breakAt > pos + 200)
					{
						len = breakAt - pos;
					}
				}
				string slice = normalized.Substring(pos, len).Trim();
				if (slice.Length > 0)
				{
					chunks.Add(new KbChunk
					{
						Source = sourceName,
						ChunkIndex = ++idx,
						Text = slice
					});
					added++;
				}
				if (pos + len >= normalized.Length)
				{
					break;
				}
				pos += Math.Max(120, len - ChunkOverlap);
			}

			if (added > 0)
			{
				indexedSources.Add(sourceName);
				RebuildMemoryIndex();
				Save();
			}
			return added;
		}

		public int IndexFile(string filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
			{
				return 0;
			}
			string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
			string name = Path.GetFileName(filePath);
			string content = null;
			try
			{
				if (ext == ".docx")
				{
					content = OfficeSuite.ReadDocxIndexed(filePath);
				}
				else if (ext == ".xlsx")
				{
					content = OfficeSuite.ReadXlsxAsMarkdown(filePath);
				}
				else if (ext == ".pptx")
				{
					content = OfficeSuite.ReadPptxAsMarkdown(filePath);
				}
				else if (ext == ".txt" || ext == ".md" || ext == ".csv" || ext == ".json" || ext == ".xml" || ext == ".yaml" || ext == ".yml"
					|| ext == ".cs" || ext == ".py" || ext == ".js" || ext == ".ts" || ext == ".java" || ext == ".cpp" || ext == ".c" || ext == ".h"
					|| ext == ".html" || ext == ".css" || ext == ".sql" || ext == ".ps1" || ext == ".bat" || ext == ".cmd")
				{
					content = File.ReadAllText(filePath, Encoding.UTF8);
				}
			}
			catch
			{
				return 0;
			}
			return string.IsNullOrWhiteSpace(content) ? 0 : IndexText(name, content);
		}

		public int IndexDirectory(string dirPath, out int filesIndexed)
		{
			filesIndexed = 0;
			if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
			{
				return 0;
			}
			int totalChunks = 0;
			foreach (string file in Directory.GetFiles(dirPath, "*.*", SearchOption.AllDirectories))
			{
				if (file.IndexOf("\\.git\\", StringComparison.OrdinalIgnoreCase) >= 0
					|| file.IndexOf("\\node_modules\\", StringComparison.OrdinalIgnoreCase) >= 0
					|| file.IndexOf("\\__pycache__\\", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					continue;
				}
				int c = IndexFile(file);
				if (c > 0)
				{
					filesIndexed++;
					totalChunks += c;
				}
			}
			return totalChunks;
		}

		public void Clear()
		{
			chunks.Clear();
			indexedSources.Clear();
			RebuildMemoryIndex();
			try { if (File.Exists(indexPath)) File.Delete(indexPath); } catch { }
		}

		public List<KbHit> Query(string query, int topK)
		{
			List<KbHit> results = new List<KbHit>();
			if (chunks.Count == 0 || string.IsNullOrWhiteSpace(query))
			{
				return results;
			}

			List<string> qWords = TokenizeWords(query);
			List<string> qBigrams = TokenizeCjkBigrams(query);
			int n = chunks.Count;

			// 1. BM25 词项打分
			Dictionary<int, double> bm25Scores = new Dictionary<int, double>();
			const double k1 = 1.5;
			const double b = 0.75;
			foreach (string term in qWords)
			{
				Dictionary<int, int> post;
				if (!wordPostings.TryGetValue(term, out post) || post.Count == 0) continue;
				double idf = Math.Log(1.0 + (n - post.Count + 0.5) / (post.Count + 0.5));
				foreach (KeyValuePair<int, int> kv in post)
				{
					int docId = kv.Key;
					int tf = kv.Value;
					double dl = chunkWordLengths[docId];
					double score = idf * ((tf * (k1 + 1.0)) / (tf + k1 * (1.0 - b + b * dl / avgWordLen)));
					double prev;
					bm25Scores[docId] = bm25Scores.TryGetValue(docId, out prev) ? (prev + score) : score;
				}
			}

			// 2. CJK 双字语义切片 TF-IDF 打分
			Dictionary<int, double> bigramScores = new Dictionary<int, double>();
			foreach (string bg in qBigrams)
			{
				Dictionary<int, int> post;
				if (!bigramPostings.TryGetValue(bg, out post) || post.Count == 0) continue;
				double idf = Math.Log(1.0 + (double)n / (post.Count + 1.0));
				foreach (KeyValuePair<int, int> kv in post)
				{
					int docId = kv.Key;
					double score = (1.0 + Math.Log(kv.Value)) * idf;
					double prev;
					bigramScores[docId] = bigramScores.TryGetValue(docId, out prev) ? (prev + score) : score;
				}
			}

			// 3. RRF (Reciprocal Rank Fusion) 混合融合
			Dictionary<int, double> rrf = new Dictionary<int, double>();
			const double rrfK = 60.0;
			int rank = 0;
			foreach (KeyValuePair<int, double> kv in bm25Scores.OrderByDescending(delegate(KeyValuePair<int, double> x) { return x.Value; }).Take(40))
			{
				rank++;
				double prev;
				rrf[kv.Key] = (rrf.TryGetValue(kv.Key, out prev) ? prev : 0.0) + (1.0 / (rrfK + rank));
			}
			rank = 0;
			foreach (KeyValuePair<int, double> kv in bigramScores.OrderByDescending(delegate(KeyValuePair<int, double> x) { return x.Value; }).Take(40))
			{
				rank++;
				double prev;
				rrf[kv.Key] = (rrf.TryGetValue(kv.Key, out prev) ? prev : 0.0) + (1.0 / (rrfK + rank));
			}

			foreach (KeyValuePair<int, double> kv in rrf.OrderByDescending(delegate(KeyValuePair<int, double> x) { return x.Value; }).Take(Math.Max(1, topK)))
			{
				results.Add(new KbHit { Chunk = chunks[kv.Key], Score = kv.Value });
			}
			return results;
		}

		public string BuildRagContextBlock(string query, int topK, int maxChars)
		{
			List<KbHit> hits = Query(query, topK);
			if (hits.Count == 0)
			{
				return null;
			}
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("[本地知识库精准召回片段（回答时请优先依据以下材料并标注出处）]");
			foreach (KbHit h in hits)
			{
				string entry = string.Format("【来源：{0} #片段{1}】\r\n{2}\r\n\r\n", h.Chunk.Source, h.Chunk.ChunkIndex, h.Chunk.Text);
				if (sb.Length + entry.Length > maxChars)
				{
					break;
				}
				sb.Append(entry);
			}
			return sb.ToString().Trim();
		}

		private void RebuildMemoryIndex()
		{
			wordPostings.Clear();
			bigramPostings.Clear();
			chunkWordLengths.Clear();
			long totalWords = 0;
			for (int i = 0; i < chunks.Count; i++)
			{
				string text = chunks[i].Text ?? "";
				List<string> words = TokenizeWords(text);
				chunkWordLengths.Add(Math.Max(1, words.Count));
				totalWords += Math.Max(1, words.Count);
				foreach (string w in words)
				{
					Dictionary<int, int> post;
					if (!wordPostings.TryGetValue(w, out post))
					{
						post = new Dictionary<int, int>();
						wordPostings[w] = post;
					}
					int c;
					post[i] = post.TryGetValue(i, out c) ? (c + 1) : 1;
				}
				List<string> bigrams = TokenizeCjkBigrams(text);
				foreach (string bg in bigrams)
				{
					Dictionary<int, int> post;
					if (!bigramPostings.TryGetValue(bg, out post))
					{
						post = new Dictionary<int, int>();
						bigramPostings[bg] = post;
					}
					int c;
					post[i] = post.TryGetValue(i, out c) ? (c + 1) : 1;
				}
			}
			avgWordLen = chunks.Count > 0 ? Math.Max(1.0, (double)totalWords / chunks.Count) : 1.0;
		}

		private static List<string> TokenizeWords(string text)
		{
			List<string> tokens = new List<string>();
			StringBuilder latin = new StringBuilder();
			for (int i = 0; i < text.Length; i++)
			{
				char ch = text[i];
				if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_')
				{
					latin.Append(char.ToLowerInvariant(ch));
				}
				else
				{
					if (latin.Length >= 2)
					{
						tokens.Add(latin.ToString());
					}
					latin.Length = 0;
					if (IsCjk(ch))
					{
						tokens.Add(ch.ToString());
					}
				}
			}
			if (latin.Length >= 2)
			{
				tokens.Add(latin.ToString());
			}
			return tokens;
		}

		private static List<string> TokenizeCjkBigrams(string text)
		{
			List<string> list = new List<string>();
			char prev = '\0';
			for (int i = 0; i < text.Length; i++)
			{
				char ch = text[i];
				if (IsCjk(ch))
				{
					if (prev != '\0')
					{
						list.Add(new string(new char[] { prev, ch }));
					}
					prev = ch;
				}
				else
				{
					prev = '\0';
				}
			}
			return list;
		}

		private static bool IsCjk(char ch)
		{
			return (ch >= '\u4e00' && ch <= '\u9fff') || (ch >= '\u3400' && ch <= '\u4dbf');
		}

		private void Save()
		{
			try
			{
				JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 67108864 };
				List<Dictionary<string, object>> arr = new List<Dictionary<string, object>>(chunks.Count);
				foreach (KbChunk c in chunks)
				{
					Dictionary<string, object> d = new Dictionary<string, object>();
					d["s"] = c.Source;
					d["i"] = c.ChunkIndex;
					d["t"] = c.Text;
					arr.Add(d);
				}
				File.WriteAllText(indexPath, ser.Serialize(arr), Encoding.UTF8);
			}
			catch
			{
			}
		}

		private void Load()
		{
			if (!File.Exists(indexPath))
			{
				return;
			}
			try
			{
				JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 67108864 };
				object[] arr = ser.DeserializeObject(File.ReadAllText(indexPath, Encoding.UTF8)) as object[];
				if (arr == null) return;
				foreach (object item in arr)
				{
					Dictionary<string, object> d = item as Dictionary<string, object>;
					if (d == null) continue;
					string src = d.ContainsKey("s") ? Convert.ToString(d["s"] ?? "") : "";
					string txt = d.ContainsKey("t") ? Convert.ToString(d["t"] ?? "") : "";
					int idx = d.ContainsKey("i") ? Convert.ToInt32(d["i"]) : 1;
					if (!string.IsNullOrEmpty(src) && !string.IsNullOrEmpty(txt))
					{
						chunks.Add(new KbChunk { Source = src, ChunkIndex = idx, Text = txt });
						indexedSources.Add(src);
					}
				}
				RebuildMemoryIndex();
			}
			catch
			{
			}
		}
	}
}
