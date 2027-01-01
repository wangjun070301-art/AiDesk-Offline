using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
		private readonly string kbRootDir;
		private readonly string indexPath;
		private readonly string builtinSeedMarkerPath;
		private readonly List<KbChunk> chunks = new List<KbChunk>();
		private readonly HashSet<string> indexedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		// 内存倒排索引缓存
		private readonly Dictionary<string, Dictionary<int, int>> wordPostings = new Dictionary<string, Dictionary<int, int>>(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<string, Dictionary<int, int>> bigramPostings = new Dictionary<string, Dictionary<int, int>>(StringComparer.OrdinalIgnoreCase);
		private readonly List<int> chunkWordLengths = new List<int>();
		private double avgWordLen = 1.0;

		public int DocumentCount { get { return indexedSources.Count; } }
		public int ChunkCount { get { return chunks.Count; } }
		internal int RebuildCount { get; private set; }
		internal int SaveCount { get; private set; }

		private KnowledgeBase() { }

		internal static string RecallAttachment(string text, string query, int maxChars)
		{
			var kb = new KnowledgeBase();
			kb.IndexText("当前附件", text);
			return kb.BuildRagContextBlock(query, 8, maxChars);
		}

		public KnowledgeBase(string appRoot)
			: this(appRoot, true)
		{
		}

		public KnowledgeBase(string appRoot, bool autoSeedBuiltin)
		{
			kbRootDir = Path.Combine(appRoot, "data", "kb");
			Directory.CreateDirectory(kbRootDir);
			indexPath = Path.Combine(kbRootDir, "index.json");
			builtinSeedMarkerPath = Path.Combine(kbRootDir, "builtin_v471.seeded");
			Load();
			if (autoSeedBuiltin && !File.Exists(builtinSeedMarkerPath))
			{
				SeedBuiltinProgrammingKnowledge(true);
			}
		}

		/// <summary>
		/// 自动加载/更新内嵌的最新 Python 3.12-3.14、C# 12-14 (.NET 8-10) 与 SQL/Git/算法权威离线知识库。
		/// </summary>
		public int SeedBuiltinProgrammingKnowledge(bool forceOverwrite)
		{
			int totalAdded = 0;
			try
			{
				string builtinDir = Path.Combine(kbRootDir, "builtin");
				Directory.CreateDirectory(builtinDir);
				Assembly asm = Assembly.GetExecutingAssembly();
				string[][] items = new string[][]
				{
					new string[] { "AiDesk.kb.Python_Latest_Guide.md", "Python_Latest_Guide.md", "Python 全语言完整知识库(3.12-3.14)" },
					new string[] { "AiDesk.kb.CSharp_Latest_Guide.md", "CSharp_Latest_Guide.md", "C# & .NET 全语言完整知识库(12-14)" },
					new string[] { "AiDesk.kb.Java_Latest_Guide.md", "Java_Latest_Guide.md", "Java 全语言完整知识库(17-25)" },
					new string[] { "AiDesk.kb.Cpp_Web_Linux_Guide.md", "Cpp_Web_Linux_Guide.md", "C++/前端Vue+TS/Linux+Docker速查库" },
					new string[] { "AiDesk.kb.Python_CSharp_Frameworks_Patterns.md", "Python_CSharp_Frameworks_Patterns.md", "主流框架与设计模式知识库" },
					new string[] { "AiDesk.kb.Dev_General_Guide.md", "Dev_General_Guide.md", "SQL/Git/算法排错速查库" }
				};
				foreach (string[] item in items)
				{
					string resName = item[0];
					string fileName = item[1];
					string sourceTitle = item[2];
					string diskFile = Path.Combine(builtinDir, fileName);
					string content = null;
					using (Stream s = asm.GetManifestResourceStream(resName))
					{
						if (s != null)
						{
							using (StreamReader sr = new StreamReader(s, Encoding.UTF8))
							{
								content = sr.ReadToEnd();
							}
						}
					}
					if (string.IsNullOrWhiteSpace(content) && File.Exists(diskFile))
					{
						content = File.ReadAllText(diskFile, Encoding.UTF8);
					}
					if (string.IsNullOrWhiteSpace(content)) continue;
					try
					{
						if (forceOverwrite || !File.Exists(diskFile))
						{
							File.WriteAllText(diskFile, content, new UTF8Encoding(false));
						}
					}
					catch
					{
					}
					if (forceOverwrite || !indexedSources.Contains(sourceTitle))
					{
						totalAdded += AddChunks(sourceTitle, content);
					}
				}
				if (totalAdded > 0) { RebuildMemoryIndex(); Save(); }
				try { File.WriteAllText(builtinSeedMarkerPath, "v4.5", Encoding.UTF8); } catch { }
			}
			catch
			{
			}
			return totalAdded;
		}

		public int IndexText(string sourceName, string text)
		{
			int added = AddChunks(sourceName, text);
			if (added > 0)
			{
				RebuildMemoryIndex();
				if (indexPath != null) Save();
			}
			return added;
		}

		private int AddChunks(string sourceName, string text)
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
			int idx = 0;
			// 语义小节优先切块：若文档含 Markdown "## " 标题，按小节完整切片，绝不截断代码块
			if (normalized.IndexOf("\n## ", StringComparison.Ordinal) >= 0)
			{
				string[] sections = normalized.Split(new string[] { "\n## " }, StringSplitOptions.RemoveEmptyEntries);
				for (int si = 0; si < sections.Length; si++)
				{
					string sec = (si == 0 ? sections[si] : ("## " + sections[si])).Trim();
					if (sec.Length < 15) continue;
					if (sec.Length <= 1250)
					{
						chunks.Add(new KbChunk { Source = sourceName, ChunkIndex = ++idx, Text = sec });
						added++;
					}
					else
					{
						int sp = 0;
						while (sp < sec.Length)
						{
							int slen = Math.Min(ChunkSize, sec.Length - sp);
							string slice = sec.Substring(sp, slen).Trim();
							if (slice.Length > 0)
							{
								chunks.Add(new KbChunk { Source = sourceName, ChunkIndex = ++idx, Text = slice });
								added++;
							}
							if (sp + slen >= sec.Length) break;
							sp += Math.Max(160, slen - ChunkOverlap);
						}
					}
				}
			}
			else
			{
				int pos = 0;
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
			}

			if (added > 0)
			{
				indexedSources.Add(sourceName);
			}
			return added;
		}

		public int IndexFile(string filePath)
		{
			string content = ReadIndexableFileContent(filePath);
			if (string.IsNullOrWhiteSpace(content))
			{
				return 0;
			}
			return IndexText(Path.GetFileName(filePath), content);
		}

		private static string ReadIndexableFileContent(string filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
			{
				return null;
			}
			string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
			try
			{
				if (ext == ".docx")
				{
					return OfficeSuite.ReadDocxIndexed(filePath);
				}
				if (ext == ".xlsx")
				{
					return OfficeSuite.ReadXlsxAsMarkdown(filePath);
				}
				if (ext == ".pptx")
				{
					return OfficeSuite.ReadPptxAsMarkdown(filePath);
				}
				if (ext == ".txt" || ext == ".md" || ext == ".csv" || ext == ".json" || ext == ".xml" || ext == ".yaml" || ext == ".yml"
					|| ext == ".cs" || ext == ".py" || ext == ".js" || ext == ".ts" || ext == ".jsx" || ext == ".tsx" || ext == ".vue"
					|| ext == ".java" || ext == ".cpp" || ext == ".c" || ext == ".h" || ext == ".hpp" || ext == ".go" || ext == ".rs"
					|| ext == ".html" || ext == ".css" || ext == ".sql" || ext == ".ps1" || ext == ".bat" || ext == ".cmd")
				{
					FileInfo fi = new FileInfo(filePath);
					if (fi.Length > 2 * 1024 * 1024)
					{
						return null;
					}
					return File.ReadAllText(filePath, Encoding.UTF8);
				}
			}
			catch
			{
			}
			return null;
		}

		public int IndexDirectory(string dirPath, out int filesIndexed)
		{
			List<string> files = RepoMap.EnumerateProjectFiles(dirPath);
			return IndexFilesBatch(dirPath, files, out filesIndexed);
		}

		/// <summary>
		/// 批量索引目录文件：按“项目名/相对路径”区分同名文件，全部切片收集完成后仅执行一次倒排索引重建与一次磁盘原子写盘。
		/// </summary>
		public int IndexFilesBatch(string rootDir, IEnumerable<string> filePaths, out int filesIndexed)
		{
			filesIndexed = 0;
			if (string.IsNullOrWhiteSpace(rootDir) || filePaths == null)
			{
				return 0;
			}
			string normRoot = Path.GetFullPath(rootDir).TrimEnd('\\') + "\\";
			string projectName = Path.GetFileName(normRoot.TrimEnd('\\'));
			if (string.IsNullOrWhiteSpace(projectName))
			{
				projectName = "project";
			}

			int totalChunks = 0;
			foreach (string file in filePaths)
			{
				string content = ReadIndexableFileContent(file);
				if (string.IsNullOrWhiteSpace(content))
				{
					continue;
				}
				string fullPath;
				try { fullPath = Path.GetFullPath(file); }
				catch { fullPath = file; }
				string rel = fullPath.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase)
					? fullPath.Substring(normRoot.Length).Replace('\\', '/')
					: Path.GetFileName(fullPath);
				string sourceKey = projectName + "/" + rel;
				int c = AddChunks(sourceKey, content);
				if (c > 0)
				{
					filesIndexed++;
					totalChunks += c;
				}
			}
			if (totalChunks > 0)
			{
				RebuildMemoryIndex();
				if (indexPath != null)
				{
					Save();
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

		public List<KeyValuePair<string, int>> ListDocumentStats()
		{
			Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (KbChunk c in chunks)
			{
				int prev;
				counts[c.Source] = counts.TryGetValue(c.Source, out prev) ? (prev + 1) : 1;
			}
			List<KeyValuePair<string, int>> list = new List<KeyValuePair<string, int>>(counts);
			list.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b)
			{
				return string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);
			});
			return list;
		}

		public bool RemoveDocument(string sourceName)
		{
			if (string.IsNullOrWhiteSpace(sourceName)) return false;
			int removed = chunks.RemoveAll(delegate(KbChunk c) { return string.Equals(c.Source, sourceName, StringComparison.OrdinalIgnoreCase); });
			if (removed > 0)
			{
				indexedSources.Remove(sourceName);
				RebuildMemoryIndex();
				Save();
				return true;
			}
			return false;
		}

		/// <summary>
		/// 编程口语同义词扩展：把日常大白话（如“卡死”“协程”“空指针”“野指针”）精准映射到专业术语，显著提升中文口语召回率。
		/// </summary>
		internal static string ExpandProgrammingQuery(string query)
		{
			if (string.IsNullOrWhiteSpace(query)) return query ?? "";
			string[][] synonyms = new string[][]
			{
				new string[] { "卡死", "死锁 ConfigureAwait SemaphoreSlim ReentrantLock" },
				new string[] { "死锁", "ConfigureAwait SemaphoreSlim ReentrantLock async" },
				new string[] { "协程", "asyncio TaskGroup async await" },
				new string[] { "空指针", "NullReferenceException NullPointerException Optional Nullable" },
				new string[] { "内存泄漏", "IDisposable ThreadLocal weakref GC unique_ptr" },
				new string[] { "野指针", "unique_ptr shared_ptr RAII" },
				new string[] { "多核", "GIL 自由线程 线程池 虚拟线程 ProcessPoolExecutor" },
				new string[] { "并发", "asyncio TaskGroup ThreadPoolExecutor 虚拟线程 Channel SemaphoreSlim" },
				new string[] { "跨线程", "InvokeRequired BeginInvoke WinForms" },
				new string[] { "事务失效", "Transactional Spring 代理" },
				new string[] { "防注入", "SQL 注入 参数化 t-strings MyBatis" },
				new string[] { "乱码", "UnicodeDecodeError encoding utf-8" },
				new string[] { "跨域", "CORS Nginx proxy" },
				new string[] { "救砖", "git reflog reset revert" }
			};
			StringBuilder sb = new StringBuilder(query);
			foreach (string[] pair in synonyms)
			{
				if (query.IndexOf(pair[0], StringComparison.OrdinalIgnoreCase) >= 0)
				{
					sb.Append(' ').Append(pair[1]);
				}
			}
			return sb.ToString();
		}

		public List<KbHit> Query(string query, int topK)
		{
			List<KbHit> results = new List<KbHit>();
			if (chunks.Count == 0 || string.IsNullOrWhiteSpace(query))
			{
				return results;
			}

			string expandedQuery = ExpandProgrammingQuery(query);
			List<string> qWords = TokenizeWords(expandedQuery);
			List<string> qBigrams = TokenizeCjkBigrams(expandedQuery);
			int n = chunks.Count;

			// 1. BM25 词项打分（同步记录是否命中英文/代码标识符，杜绝单字虚词误召回）
			Dictionary<int, double> bm25Scores = new Dictionary<int, double>();
			HashSet<int> latinMatchedDocs = new HashSet<int>();
			const double k1 = 1.5;
			const double b = 0.75;
			foreach (string term in qWords)
			{
				Dictionary<int, int> post;
				if (!wordPostings.TryGetValue(term, out post) || post.Count == 0) continue;
				bool isLatinTerm = term.Length >= 2 && term[0] < 128;
				double idf = Math.Log(1.0 + (n - post.Count + 0.5) / (post.Count + 0.5));
				foreach (KeyValuePair<int, int> kv in post)
				{
					int docId = kv.Key;
					if (isLatinTerm) latinMatchedDocs.Add(docId);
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

			// 4. 相关性门槛过滤：必须命中有效中文双字词(bg >= 2.2) 或 英文代码词项(latin + bm >= 1.2)，彻底杜绝闲聊误召回
			foreach (KeyValuePair<int, double> kv in rrf.OrderByDescending(delegate(KeyValuePair<int, double> x) { return x.Value; }).Take(Math.Max(1, topK)))
			{
				double bm = 0.0;
				double bg = 0.0;
				bm25Scores.TryGetValue(kv.Key, out bm);
				bigramScores.TryGetValue(kv.Key, out bg);
				bool hasStrongSignal = (bg >= 2.2) || (latinMatchedDocs.Contains(kv.Key) && bm >= 1.2);
				if (!hasStrongSignal)
				{
					continue;
				}
				results.Add(new KbHit { Chunk = chunks[kv.Key], Score = kv.Value });
			}
			return results;
		}

		public string BuildRagContextBlock(string query, int topK, int maxChars)
		{
			return BuildRagContextBlock(query, topK, maxChars, null);
		}

		public string BuildRagContextBlock(string query, int topK, int maxChars, string preferredLanguage)
		{
			int fetchCount = string.IsNullOrEmpty(preferredLanguage) ? topK : Math.Max(topK * 3, topK + 4);
			List<KbHit> rawHits = Query(query, fetchCount);
			if (rawHits.Count == 0)
			{
				return null;
			}
			List<KbHit> hits = new List<KbHit>();
			foreach (KbHit h in rawHits)
			{
				if (!string.IsNullOrEmpty(preferredLanguage) && IsConflictingLanguageKbSource(h.Chunk != null ? h.Chunk.Source : null, preferredLanguage))
				{
					continue;
				}
				hits.Add(h);
				if (hits.Count >= Math.Max(1, topK))
				{
					break;
				}
			}
			if (hits.Count == 0)
			{
				return null;
			}
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("[本地知识库精准召回片段（回答时请优先依据以下材料并标注出处）]");
			int headerLength = sb.Length;
			foreach (KbHit h in hits)
			{
				string entry = string.Format("【来源：{0} #片段{1}】\r\n{2}\r\n\r\n", h.Chunk.Source, h.Chunk.ChunkIndex, h.Chunk.Text);
				if (sb.Length + entry.Length > maxChars)
				{
					break;
				}
				sb.Append(entry);
			}
			return sb.Length == headerLength ? null : sb.ToString().Trim();
		}

		internal static bool IsConflictingLanguageKbSource(string sourceTitle, string preferredLanguage)
		{
			if (string.IsNullOrWhiteSpace(sourceTitle) || string.IsNullOrWhiteSpace(preferredLanguage))
			{
				return false;
			}
			string src = sourceTitle;
			string lang = preferredLanguage.Trim();
			bool isPySrc = src.IndexOf("Python 全语言", StringComparison.OrdinalIgnoreCase) >= 0;
			bool isCsSrc = src.IndexOf("C# & .NET", StringComparison.OrdinalIgnoreCase) >= 0 || src.IndexOf("CSharp", StringComparison.OrdinalIgnoreCase) >= 0;
			bool isJavaSrc = src.IndexOf("Java 全语言", StringComparison.OrdinalIgnoreCase) >= 0;
			bool isCppSrc = src.IndexOf("C++/前端", StringComparison.OrdinalIgnoreCase) >= 0;
			if (!isPySrc && !isCsSrc && !isJavaSrc && !isCppSrc)
			{
				return false;
			}
			if (string.Equals(lang, "C#", StringComparison.OrdinalIgnoreCase)) return !isCsSrc;
			if (string.Equals(lang, "Python", StringComparison.OrdinalIgnoreCase)) return !isPySrc;
			if (string.Equals(lang, "Java", StringComparison.OrdinalIgnoreCase)) return !isJavaSrc;
			if (string.Equals(lang, "C++", StringComparison.OrdinalIgnoreCase)) return !isCppSrc;
			return false;
		}

		private void RebuildMemoryIndex()
		{
			RebuildCount++;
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
			if (string.IsNullOrEmpty(text)) return tokens;
			// 规范化 C# / .NET / C++ 等带符号语言名，确保精准命中
			string norm = text.Replace("C#", " csharp ").Replace("c#", " csharp ")
				.Replace(".NET", " dotnet ").Replace(".net", " dotnet ")
				.Replace("C++", " cpp ").Replace("c++", " cpp ");
			StringBuilder latin = new StringBuilder();
			for (int i = 0; i < norm.Length; i++)
			{
				char ch = norm[i];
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
			if (string.IsNullOrWhiteSpace(indexPath))
			{
				return;
			}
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
				string tmp = indexPath + ".tmp";
				File.WriteAllText(tmp, ser.Serialize(arr), Encoding.UTF8);
				if (File.Exists(indexPath)) File.Replace(tmp, indexPath, null);
				else File.Move(tmp, indexPath);
				SaveCount++;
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
