using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Packaging;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Xml;

namespace AiDesk
{
	internal static class OfficeSuite
	{
		private const string RelOfficeDoc = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
		private const string RelStyles = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles";
		private const string RelWorksheet = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet";
		private const string RelSlide = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide";
		private const string RelSlideLayout = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout";
		private const string RelSlideMaster = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster";
		private const string RelTheme = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme";

		public static bool IsOfficeExtension(string ext)
		{
			switch ((ext ?? "").ToLowerInvariant())
			{
			case ".docx":
			case ".doc":
			case ".xlsx":
			case ".xls":
			case ".pptx":
			case ".ppt":
				return true;
			default:
				return false;
			}
		}

		public static string ExtractToMarkdown(string root, string path, CancellationToken token)
		{
			string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
			if (ext == ".xlsx")
			{
				return ReadXlsxAsMarkdown(path);
			}
			if (ext == ".pptx")
			{
				return ReadPptxAsMarkdown(path);
			}
			if (ext == ".xls" || ext == ".ppt")
			{
				string targetExt = (ext == ".xls") ? "xlsx" : "pptx";
				string tempDir = Path.Combine(root, "data", "office-tmp", Guid.NewGuid().ToString("N"));
				Directory.CreateDirectory(tempDir);
				try
				{
					string converted = ConvertWithLibreOffice(root, path, tempDir, targetExt, token);
					return (targetExt == "xlsx") ? ReadXlsxAsMarkdown(converted) : ReadPptxAsMarkdown(converted);
				}
				finally
				{
					TryDeleteDir(tempDir);
				}
			}
			return null;
		}

		// =========================================================================
		// 0. 模型动作自动执行器 (<office_action>...</office_action>) + 自动快照撤销与结构校验
		// =========================================================================

		private static readonly Stack<KeyValuePair<string, string>> undoStack = new Stack<KeyValuePair<string, string>>();

		public static bool HasUndoSnapshot
		{
			get { return undoStack.Count > 0; }
		}

		public static string SaveSnapshotBackup(string root, string targetPath)
		{
			if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
			{
				return null;
			}
			string snapDir = Path.Combine(root, "data", "snapshots");
			Directory.CreateDirectory(snapDir);
			string snapName = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff_") + Path.GetFileName(targetPath);
			string snapPath = Path.Combine(snapDir, snapName);
			File.Copy(targetPath, snapPath, true);
			undoStack.Push(new KeyValuePair<string, string>(targetPath, snapPath));
			return snapPath;
		}

		public static bool UndoLastModification(out string restoredPath)
		{
			restoredPath = null;
			while (undoStack.Count > 0)
			{
				KeyValuePair<string, string> entry = undoStack.Pop();
				if (File.Exists(entry.Value))
				{
					string dir = Path.GetDirectoryName(entry.Key);
					if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
					File.Copy(entry.Value, entry.Key, true);
					restoredPath = entry.Key;
					return true;
				}
			}
			return false;
		}

		public static void ValidateOfficePackage(string path)
		{
			if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
			{
				throw new InvalidOperationException("生成的 Office 文件不存在。");
			}
			FileInfo fi = new FileInfo(path);
			if (fi.Length < 512)
			{
				throw new InvalidOperationException("生成的 Office 文件体积异常偏小，可能已损坏。");
			}
			string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
			if (ext != ".docx" && ext != ".xlsx" && ext != ".pptx")
			{
				return;
			}
			using (Package pkg = Package.Open(path, FileMode.Open, FileAccess.Read))
			{
				string mustHave = (ext == ".docx") ? "/word/document.xml" : ((ext == ".xlsx") ? "/xl/workbook.xml" : "/ppt/presentation.xml");
				if (!pkg.PartExists(new Uri(mustHave, UriKind.Relative)))
				{
					throw new InvalidOperationException("生成的 Office 包结构不完整，缺少核心部件：" + mustHave);
				}
			}
		}

		public static string ProcessModelResponseActions(string root, string modelResponse, IEnumerable<string> attachmentPaths, out List<string> generatedFiles)
		{
			List<string> errors;
			return ProcessModelResponseActionsDetailed(root, modelResponse, attachmentPaths, out generatedFiles, out errors);
		}

		internal static bool HasOfficeAttachment(IEnumerable<string> attachmentPaths)
		{
			if (attachmentPaths == null) return false;
			foreach (string p in attachmentPaths)
			{
				if (string.IsNullOrWhiteSpace(p)) continue;
				string ext = Path.GetExtension(p).ToLowerInvariant();
				if (ext == ".docx" || ext == ".xlsx" || ext == ".pptx" || ext == ".doc" || ext == ".xls" || ext == ".ppt")
				{
					return true;
				}
			}
			return false;
		}

		internal static bool IsNonRecoverableActionError(string errorMessage)
		{
			if (string.IsNullOrWhiteSpace(errorMessage)) return false;
			return errorMessage.IndexOf("未找到可修改的源", StringComparison.Ordinal) >= 0 ||
				errorMessage.IndexOf("源文件不存在", StringComparison.Ordinal) >= 0 ||
				errorMessage.IndexOf("不支持的文件格式", StringComparison.Ordinal) >= 0;
		}

		public static string ProcessModelResponseActionsDetailed(string root, string modelResponse, IEnumerable<string> attachmentPaths, out List<string> generatedFiles, out List<string> actionErrors)
		{
			generatedFiles = new List<string>();
			actionErrors = new List<string>();
			if (string.IsNullOrWhiteSpace(modelResponse))
			{
				return modelResponse;
			}
			List<string> srcList = (attachmentPaths != null) ? new List<string>(attachmentPaths) : new List<string>();
			MatchCollection matches = Regex.Matches(modelResponse, @"<office_action>\s*(\{[\s\S]*?\})\s*</office_action>", RegexOptions.IgnoreCase);
			if (matches.Count == 0)
			{
				return modelResponse;
			}

			string cleaned = modelResponse;
			foreach (Match m in matches)
			{
				string json = m.Groups[1].Value;
				try
				{
					string outFile = ExecuteModelActionJson(root, json, srcList);
					if (!string.IsNullOrEmpty(outFile))
					{
						ValidateOfficePackage(outFile);
						generatedFiles.Add(outFile);
						cleaned = cleaned.Replace(m.Value, "\r\n\r\n✅ **已生成/更新并通过结构校验**：`" + outFile + "`");
					}
				}
				catch (Exception ex)
				{
					actionErrors.Add(ex.Message);
					cleaned = cleaned.Replace(m.Value, "\r\n\r\n⚠️ **Office 文件操作失败**：" + ex.Message);
				}
			}
			return cleaned.Trim();
		}

		internal static string ExecuteModelActionJson(string root, string json, List<string> srcAttachments)
		{
			JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 67108864 };
			Dictionary<string, object> obj = ser.DeserializeObject(json) as Dictionary<string, object>;
			if (obj == null)
			{
				throw new InvalidOperationException("动作 JSON 格式无效。");
			}
			string action = GetStr(obj, "action").ToLowerInvariant();
			if (string.IsNullOrEmpty(action))
			{
				throw new InvalidOperationException("缺少 action 字段。");
			}

			string exportDir = Path.Combine(root, "data", "exports");
			Directory.CreateDirectory(exportDir);

			if (action == "create_docx")
			{
				string title = GetStr(obj, "title");
				string content = GetStr(obj, "markdown");
				if (string.IsNullOrEmpty(content)) content = GetStr(obj, "content");
				string outPath = ResolveSafeOutputPath(exportDir, GetStr(obj, "filename"), "AiDesk文档.docx", ".docx");
				ExportMarkdownToDocx(title, content, outPath);
				return outPath;
			}
			if (action == "create_xlsx")
			{
				string sheet = GetStr(obj, "sheet");
				if (string.IsNullOrEmpty(sheet)) sheet = "Sheet1";
				List<List<string>> rows = ExtractRowsArray(obj, "rows");
				if (rows.Count == 0)
				{
					string md = GetStr(obj, "markdown");
					if (!string.IsNullOrEmpty(md)) rows = ExtractFirstOrAllTableRows(md);
				}
				if (rows.Count == 0) throw new InvalidOperationException("create_xlsx 缺少有效的 rows 数据。");
				string outPath = ResolveSafeOutputPath(exportDir, GetStr(obj, "filename"), "AiDesk表格.xlsx", ".xlsx");
				WriteSimpleXlsx(outPath, sheet, rows);
				return outPath;
			}
			if (action == "create_pptx")
			{
				string title = GetStr(obj, "title");
				string outPath = ResolveSafeOutputPath(exportDir, GetStr(obj, "filename"), "AiDesk演示.pptx", ".pptx");
				List<KeyValuePair<string, List<string>>> slides = ExtractSlidesArray(obj, "slides");
				if (slides.Count > 0)
				{
					WriteSlidesToPptx(title, slides, outPath);
				}
				else
				{
					string md = GetStr(obj, "markdown");
					ExportOutlineToPptx(title, md, outPath);
				}
				return outPath;
			}
			if (action == "edit_docx")
			{
				string src = FindSourceByExt(srcAttachments, ".docx");
				if (string.IsNullOrEmpty(src)) throw new InvalidOperationException("未找到可修改的源 .docx 附件。");
				string outPath = BuildEditedPath(exportDir, src, ".docx");
				Dictionary<int, string> replaceMap = new Dictionary<int, string>();
				Dictionary<int, string> insertAfterMap = new Dictionary<int, string>();
				object editsObj;
				if (obj.TryGetValue("edits", out editsObj) && editsObj is object[])
				{
					foreach (object item in (object[])editsObj)
					{
						Dictionary<string, object> ed = item as Dictionary<string, object>;
						if (ed == null) continue;
						int idx = GetInt(ed, "paragraph", GetInt(ed, "p", 0));
						string txt = GetStr(ed, "text");
						string mode = GetStr(ed, "mode").ToLowerInvariant();
						if (idx > 0)
						{
							if (mode == "insert_after") insertAfterMap[idx] = txt;
							else replaceMap[idx] = txt;
						}
					}
				}
				List<string> append = new List<string>();
				object appObj;
				if (obj.TryGetValue("append", out appObj) && appObj is object[])
				{
					foreach (object a in (object[])appObj)
					{
						if (a != null) append.Add(a.ToString());
					}
				}
				SaveSnapshotBackup(root, outPath);
				ApplyDocxPatch(src, outPath, replaceMap, insertAfterMap, append);
				return outPath;
			}
			if (action == "edit_xlsx")
			{
				string src = FindSourceByExt(srcAttachments, ".xlsx");
				if (string.IsNullOrEmpty(src)) throw new InvalidOperationException("未找到可修改的源 .xlsx 附件。");
				string outPath = BuildEditedPath(exportDir, src, ".xlsx");
				List<CellEdit> edits = new List<CellEdit>();
				object cellsObj;
				if (obj.TryGetValue("cells", out cellsObj) && cellsObj is object[])
				{
					foreach (object item in (object[])cellsObj)
					{
						Dictionary<string, object> c = item as Dictionary<string, object>;
						if (c == null) continue;
						string cellRef = GetStr(c, "cell");
						if (!string.IsNullOrEmpty(cellRef))
						{
							edits.Add(new CellEdit
							{
								SheetName = GetStr(c, "sheet"),
								CellRef = cellRef.ToUpperInvariant(),
								Value = GetStr(c, "value")
							});
						}
					}
				}
				if (edits.Count == 0) throw new InvalidOperationException("edit_xlsx 未包含任何有效单元格修改。");
				SaveSnapshotBackup(root, outPath);
				ApplyXlsxPatch(src, outPath, edits);
				return outPath;
			}
			if (action == "edit_pptx")
			{
				string src = FindSourceByExt(srcAttachments, ".pptx");
				if (string.IsNullOrEmpty(src)) throw new InvalidOperationException("未找到可修改的源 .pptx 附件。");
				string outPath = BuildEditedPath(exportDir, src, ".pptx");
				List<SlideEdit> edits = new List<SlideEdit>();
				object editsObj;
				if (obj.TryGetValue("edits", out editsObj) && editsObj is object[])
				{
					foreach (object item in (object[])editsObj)
					{
						Dictionary<string, object> ed = item as Dictionary<string, object>;
						if (ed == null) continue;
						int slideNum = GetInt(ed, "slide", 0);
						int boxNum = GetInt(ed, "box", 1);
						string txt = GetStr(ed, "text");
						if (slideNum > 0)
						{
							edits.Add(new SlideEdit { SlideIndex = slideNum, BoxIndex = boxNum, Text = txt });
						}
					}
				}
				List<KeyValuePair<string, List<string>>> addSlides = ExtractSlidesArray(obj, "add_slides");
				SaveSnapshotBackup(root, outPath);
				ApplyPptxPatch(src, outPath, edits, addSlides);
				return outPath;
			}

			throw new InvalidOperationException("不支持的 Office 动作：" + action);
		}

		// =========================================================================
		// 1. WORD (.docx) 读取（带段落编号）、精确修改与导出
		// =========================================================================

		public static string ReadDocxIndexed(string docxPath)
		{
			using (Package pkg = Package.Open(docxPath, FileMode.Open, FileAccess.Read, FileShare.Read))
			{
				Uri docUri = new Uri("/word/document.xml", UriKind.Relative);
				if (!pkg.PartExists(docUri)) return null;
				XmlDocument xml = LoadXmlPart(pkg.GetPart(docUri));
				XmlNamespaceManager ns = new XmlNamespaceManager(xml.NameTable);
				ns.AddNamespace("w", "http://schemas.openxmlformats.org/wordprocessingml/2006/main");
				XmlNode body = xml.SelectSingleNode("/w:document/w:body", ns);
				if (body == null) return null;

				StringBuilder sb = new StringBuilder();
				int pIndex = 0;
				foreach (XmlNode child in body.ChildNodes)
				{
					if (child.LocalName == "p")
					{
						pIndex++;
						string line = ExtractWordParagraphText(child, ns);
						if (!string.IsNullOrWhiteSpace(line))
						{
							sb.Append("[P").Append(pIndex).Append("] ").AppendLine(line);
						}
					}
					else if (child.LocalName == "tbl")
					{
						string tbl = ExtractWordTableMd(child, ns);
						if (!string.IsNullOrWhiteSpace(tbl))
						{
							sb.AppendLine(tbl);
						}
					}
				}
				string res = sb.ToString().Trim();
				return res.Length > 0 ? res : null;
			}
		}

		public static void ApplyDocxPatch(string srcPath, string dstPath, Dictionary<int, string> replaceMap, Dictionary<int, string> insertAfterMap, List<string> appendParagraphs)
		{
			EnsureParentDir(dstPath);
			File.Copy(srcPath, dstPath, true);
			using (Package pkg = Package.Open(dstPath, FileMode.Open, FileAccess.ReadWrite))
			{
				Uri docUri = new Uri("/word/document.xml", UriKind.Relative);
				if (!pkg.PartExists(docUri)) throw new InvalidOperationException("无效的 Word 文档。");
				PackagePart docPart = pkg.GetPart(docUri);
				XmlDocument xml = LoadXmlPart(docPart);
				XmlNamespaceManager ns = new XmlNamespaceManager(xml.NameTable);
				ns.AddNamespace("w", "http://schemas.openxmlformats.org/wordprocessingml/2006/main");
				XmlNode body = xml.SelectSingleNode("/w:document/w:body", ns);
				if (body == null) throw new InvalidOperationException("Word 文档缺少正文节点。");

				List<XmlNode> pNodes = new List<XmlNode>();
				foreach (XmlNode child in body.ChildNodes)
				{
					if (child.LocalName == "p")
					{
						pNodes.Add(child);
					}
				}

				for (int i = 0; i < pNodes.Count; i++)
				{
					int pNum = i + 1;
					XmlNode pNode = pNodes[i];
					if (replaceMap != null && replaceMap.ContainsKey(pNum))
					{
						SetWordParagraphTextPreserveStyle(xml, pNode, ns, replaceMap[pNum] ?? "");
					}
					if (insertAfterMap != null && insertAfterMap.ContainsKey(pNum))
					{
						string[] lines = (insertAfterMap[pNum] ?? "").Replace("\r\n", "\n").Split('\n');
						XmlNode anchor = pNode;
						foreach (string ln in lines)
						{
							XmlNode newP = CreateWordParagraphNode(xml, ln);
							body.InsertAfter(newP, anchor);
							anchor = newP;
						}
					}
				}

				if (appendParagraphs != null && appendParagraphs.Count > 0)
				{
					XmlNode sectPr = body.SelectSingleNode("w:sectPr", ns);
					foreach (string ln in appendParagraphs)
					{
						XmlNode newP = CreateWordParagraphNode(xml, ln ?? "");
						if (sectPr != null) body.InsertBefore(newP, sectPr);
						else body.AppendChild(newP);
					}
				}

				using (Stream ws = docPart.GetStream(FileMode.Create, FileAccess.Write))
				{
					xml.Save(ws);
				}
			}
		}

		private static void SetWordParagraphTextPreserveStyle(XmlDocument xml, XmlNode pNode, XmlNamespaceManager ns, string newText)
		{
			string wNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
			XmlNode firstRPr = pNode.SelectSingleNode("w:r/w:rPr", ns);
			XmlNode pPr = pNode.SelectSingleNode("w:pPr", ns);

			for (int i = pNode.ChildNodes.Count - 1; i >= 0; i--)
			{
				if (pNode.ChildNodes[i] != pPr)
				{
					pNode.RemoveChild(pNode.ChildNodes[i]);
				}
			}

			XmlElement r = xml.CreateElement("w", "r", wNs);
			if (firstRPr != null)
			{
				r.AppendChild(firstRPr.CloneNode(true));
			}
			XmlElement t = xml.CreateElement("w", "t", wNs);
			t.SetAttribute("space", "http://www.w3.org/XML/1998/namespace", "preserve");
			t.InnerText = newText;
			r.AppendChild(t);
			pNode.AppendChild(r);
		}

		private static XmlNode CreateWordParagraphNode(XmlDocument xml, string text)
		{
			string wNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
			XmlElement p = xml.CreateElement("w", "p", wNs);
			XmlElement r = xml.CreateElement("w", "r", wNs);
			XmlElement t = xml.CreateElement("w", "t", wNs);
			t.SetAttribute("space", "http://www.w3.org/XML/1998/namespace", "preserve");
			t.InnerText = text;
			r.AppendChild(t);
			p.AppendChild(r);
			return p;
		}

		private static string ExtractWordParagraphText(XmlNode paragraph, XmlNamespaceManager ns)
		{
			StringBuilder sb = new StringBuilder();
			XmlNodeList nodes = paragraph.SelectNodes(".//w:t | .//w:tab | .//w:br", ns);
			if (nodes != null)
			{
				foreach (XmlNode node in nodes)
				{
					if (node.LocalName == "t") sb.Append(node.InnerText);
					else if (node.LocalName == "tab") sb.Append('\t');
					else if (node.LocalName == "br") sb.Append('\n');
				}
			}
			return sb.ToString().Trim();
		}

		private static string ExtractWordTableMd(XmlNode table, XmlNamespaceManager ns)
		{
			XmlNodeList rows = table.SelectNodes("w:tr", ns);
			if (rows == null || rows.Count == 0) return "";
			StringBuilder sb = new StringBuilder();
			bool headerDone = false;
			foreach (XmlNode row in rows)
			{
				XmlNodeList cells = row.SelectNodes("w:tc", ns);
				if (cells == null || cells.Count == 0) continue;
				sb.Append('|');
				for (int i = 0; i < cells.Count; i++)
				{
					StringBuilder ct = new StringBuilder();
					XmlNodeList ps = cells[i].SelectNodes("w:p", ns);
					if (ps != null)
					{
						foreach (XmlNode p in ps)
						{
							string t = ExtractWordParagraphText(p, ns);
							if (t.Length > 0)
							{
								if (ct.Length > 0) ct.Append(' ');
								ct.Append(t.Replace("|", "\\|").Replace("\r", "").Replace("\n", " "));
							}
						}
					}
					sb.Append(' ').Append(ct.ToString()).Append(" |");
				}
				sb.AppendLine();
				if (!headerDone)
				{
					sb.Append('|');
					for (int i = 0; i < cells.Count; i++) sb.Append(" --- |");
					sb.AppendLine();
					headerDone = true;
				}
			}
			return sb.ToString().Trim();
		}

		public static void ExportMarkdownToDocx(string title, string markdown, string outPath)
		{
			EnsureParentDir(outPath);
			if (File.Exists(outPath)) File.Delete(outPath);

			string stylesXml =
				"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
				"<w:styles xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">" +
				"  <w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\">" +
				"    <w:name w:val=\"Normal\"/>" +
				"    <w:pPr><w:spacing w:after=\"100\" w:line=\"300\" w:lineRule=\"auto\"/></w:pPr>" +
				"    <w:rPr><w:rFonts w:ascii=\"Microsoft YaHei\" w:eastAsia=\"Microsoft YaHei\" w:hAnsi=\"Microsoft YaHei\"/><w:sz w:val=\"22\"/></w:rPr>" +
				"  </w:style>" +
				"  <w:style w:type=\"paragraph\" w:styleId=\"Heading1\">" +
				"    <w:name w:val=\"heading 1\"/><w:basedOn w:val=\"Normal\"/>" +
				"    <w:pPr><w:spacing w:before=\"240\" w:after=\"120\"/></w:pPr>" +
				"    <w:rPr><w:b/><w:color w:val=\"1F3A68\"/><w:sz w:val=\"32\"/></w:rPr>" +
				"  </w:style>" +
				"  <w:style w:type=\"paragraph\" w:styleId=\"Heading2\">" +
				"    <w:name w:val=\"heading 2\"/><w:basedOn w:val=\"Normal\"/>" +
				"    <w:pPr><w:spacing w:before=\"200\" w:after=\"80\"/></w:pPr>" +
				"    <w:rPr><w:b/><w:color w:val=\"2458C1\"/><w:sz w:val=\"26\"/></w:rPr>" +
				"  </w:style>" +
				"  <w:style w:type=\"paragraph\" w:styleId=\"Heading3\">" +
				"    <w:name w:val=\"heading 3\"/><w:basedOn w:val=\"Normal\"/>" +
				"    <w:pPr><w:spacing w:before=\"160\" w:after=\"60\"/></w:pPr>" +
				"    <w:rPr><w:b/><w:sz w:val=\"24\"/></w:rPr>" +
				"  </w:style>" +
				"</w:styles>";

			StringBuilder body = new StringBuilder();
			if (!string.IsNullOrWhiteSpace(title))
			{
				body.Append(BuildWordParagraph(title.Trim(), "Heading1", false));
			}

			string[] lines = (markdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			bool inCode = false;
			List<string> tableLines = new List<string>();

			for (int i = 0; i < lines.Length; i++)
			{
				string rawLine = lines[i];
				string trimmed = rawLine.Trim();

				if (trimmed.StartsWith("```", StringComparison.Ordinal))
				{
					FlushWordTable(tableLines, body);
					inCode = !inCode;
					continue;
				}
				if (inCode)
				{
					body.Append(BuildWordCodeParagraph(rawLine));
					continue;
				}
				if (trimmed.StartsWith("|", StringComparison.Ordinal) && trimmed.EndsWith("|", StringComparison.Ordinal))
				{
					tableLines.Add(trimmed);
					continue;
				}
				FlushWordTable(tableLines, body);

				if (string.IsNullOrWhiteSpace(trimmed)) continue;
				if (trimmed == "---" || trimmed == "***")
				{
					body.Append(BuildWordParagraph("────────────────────────────────", null, false));
					continue;
				}
				if (trimmed.StartsWith("### ", StringComparison.Ordinal) || trimmed.StartsWith("#### ", StringComparison.Ordinal))
				{
					body.Append(BuildWordParagraph(StripInlineMd(trimmed.Substring(trimmed.IndexOf(' ') + 1)), "Heading3", false));
				}
				else if (trimmed.StartsWith("## ", StringComparison.Ordinal))
				{
					body.Append(BuildWordParagraph(StripInlineMd(trimmed.Substring(3)), "Heading2", false));
				}
				else if (trimmed.StartsWith("# ", StringComparison.Ordinal))
				{
					body.Append(BuildWordParagraph(StripInlineMd(trimmed.Substring(2)), "Heading1", false));
				}
				else
				{
					body.Append(BuildWordFormattedParagraph(rawLine));
				}
			}
			FlushWordTable(tableLines, body);

			string docXml =
				"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
				"<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">" +
				"<w:body>" + body.ToString() + "<w:sectPr/></w:body></w:document>";

			using (Package pkg = Package.Open(outPath, FileMode.Create))
			{
				PackagePart docPart = pkg.CreatePart(new Uri("/word/document.xml", UriKind.Relative), "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml");
				WriteUtf8Part(docPart, docXml);
				pkg.CreateRelationship(docPart.Uri, TargetMode.Internal, RelOfficeDoc, "rId1");

				PackagePart stylePart = pkg.CreatePart(new Uri("/word/styles.xml", UriKind.Relative), "application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml");
				WriteUtf8Part(stylePart, stylesXml);
				docPart.CreateRelationship(new Uri("styles.xml", UriKind.Relative), TargetMode.Internal, RelStyles, "rId1");
			}
		}

		private static string BuildWordParagraph(string text, string styleId, bool bold)
		{
			string ppr = string.IsNullOrEmpty(styleId) ? "" : ("<w:pPr><w:pStyle w:val=\"" + styleId + "\"/></w:pPr>");
			string rpr = bold ? "<w:rPr><w:b/></w:rPr>" : "";
			return "<w:p>" + ppr + "<w:r>" + rpr + "<w:t xml:space=\"preserve\">" + XmlEscape(text) + "</w:t></w:r></w:p>";
		}

		private static string BuildWordCodeParagraph(string line)
		{
			return "<w:p><w:pPr><w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"F3F5F8\"/><w:spacing w:before=\"0\" w:after=\"0\"/></w:pPr>" +
				"<w:r><w:rPr><w:rFonts w:ascii=\"Consolas\" w:eastAsia=\"Microsoft YaHei\" w:hAnsi=\"Consolas\"/><w:sz w:val=\"19\"/><w:color w:val=\"23272D\"/></w:rPr>" +
				"<w:t xml:space=\"preserve\">" + XmlEscape(line) + "</w:t></w:r></w:p>";
		}

		private static string BuildWordFormattedParagraph(string line)
		{
			StringBuilder runs = new StringBuilder();
			int i = 0;
			int len = line.Length;
			while (i < len)
			{
				if (line[i] == '`')
				{
					int close = line.IndexOf('`', i + 1);
					if (close > i + 1)
					{
						runs.Append("<w:r><w:rPr><w:rFonts w:ascii=\"Consolas\" w:eastAsia=\"Microsoft YaHei\" w:hAnsi=\"Consolas\"/><w:color w:val=\"AC2A4A\"/><w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"E7EBF2\"/></w:rPr><w:t xml:space=\"preserve\">")
							.Append(XmlEscape(line.Substring(i + 1, close - i - 1))).Append("</w:t></w:r>");
						i = close + 1;
						continue;
					}
				}
				if (i + 1 < len && line[i] == '*' && line[i + 1] == '*')
				{
					int close = line.IndexOf("**", i + 2, StringComparison.Ordinal);
					if (close > i + 2)
					{
						runs.Append("<w:r><w:rPr><w:b/></w:rPr><w:t xml:space=\"preserve\">").Append(XmlEscape(line.Substring(i + 2, close - i - 2))).Append("</w:t></w:r>");
						i = close + 2;
						continue;
					}
				}
				int nextSpecial = len;
				int n1 = line.IndexOf('`', i);
				int n2 = line.IndexOf("**", i, StringComparison.Ordinal);
				if (n1 >= 0 && n1 < nextSpecial) nextSpecial = n1;
				if (n2 >= 0 && n2 < nextSpecial) nextSpecial = n2;
				if (nextSpecial == i) nextSpecial = i + 1;
				runs.Append("<w:r><w:t xml:space=\"preserve\">").Append(XmlEscape(line.Substring(i, nextSpecial - i))).Append("</w:t></w:r>");
				i = nextSpecial;
			}
			return "<w:p>" + runs.ToString() + "</w:p>";
		}

		private static void FlushWordTable(List<string> tableLines, StringBuilder body)
		{
			if (tableLines.Count == 0) return;
			List<List<string>> rows = ParseMarkdownTableRows(tableLines);
			tableLines.Clear();
			if (rows.Count == 0) return;
			body.Append("<w:tbl><w:tblPr><w:tblBorders>" +
				"<w:top w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"CBD2DC\"/>" +
				"<w:left w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"CBD2DC\"/>" +
				"<w:bottom w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"CBD2DC\"/>" +
				"<w:right w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"CBD2DC\"/>" +
				"<w:insideH w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"CBD2DC\"/>" +
				"<w:insideV w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"CBD2DC\"/>" +
				"</w:tblBorders></w:tblPr>");
			for (int r = 0; r < rows.Count; r++)
			{
				body.Append("<w:tr>");
				bool isHeader = (r == 0);
				for (int c = 0; c < rows[r].Count; c++)
				{
					string shd = isHeader ? "<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"EEF2F8\"/>" : "";
					body.Append("<w:tc><w:tcPr>").Append(shd).Append("</w:tcPr>")
						.Append(BuildWordParagraph(StripInlineMd(rows[r][c]), null, isHeader))
						.Append("</w:tc>");
				}
				body.Append("</w:tr>");
			}
			body.Append("</w:tbl>");
		}

		// =========================================================================
		// 2. EXCEL (.xlsx) 读取、精确单元格修改与生成
		// =========================================================================

		internal sealed class CellEdit
		{
			public string SheetName { get; set; }
			public string CellRef { get; set; }
			public string Value { get; set; }
		}

		public static void ApplyXlsxPatch(string srcPath, string dstPath, List<CellEdit> edits)
		{
			Dictionary<string, List<CellEdit>> bySheet = new Dictionary<string, List<CellEdit>>();
			using (Package source = Package.Open(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read))
			{
				List<KeyValuePair<string, string>> sheets = LoadWorkbookSheets(source);
				if (sheets.Count == 0) throw new InvalidOperationException("Excel 中没有工作表。");

				foreach (CellEdit ed in edits)
				{
					string targetPart = sheets[0].Value;
					if (!string.IsNullOrWhiteSpace(ed.SheetName))
					{
						targetPart = sheets.Find(delegate(KeyValuePair<string, string> sheet)
						{
							return string.Equals(sheet.Key, ed.SheetName, StringComparison.OrdinalIgnoreCase);
						}).Value;
						if (targetPart == null) throw new InvalidOperationException("Excel 中未找到工作表：" + ed.SheetName);
					}
					if (!bySheet.ContainsKey(targetPart)) bySheet[targetPart] = new List<CellEdit>();
					bySheet[targetPart].Add(ed);
				}
			}

			EnsureParentDir(dstPath);
			File.Copy(srcPath, dstPath, true);
			using (Package pkg = Package.Open(dstPath, FileMode.Open, FileAccess.ReadWrite))
			{
				foreach (KeyValuePair<string, List<CellEdit>> kv in bySheet)
				{
					string partPath = kv.Key.StartsWith("/", StringComparison.Ordinal) ? kv.Key : ("/xl/" + kv.Key.TrimStart('/'));
					Uri uri = new Uri(partPath, UriKind.Relative);
					if (!pkg.PartExists(uri)) continue;

					PackagePart wsPart = pkg.GetPart(uri);
					XmlDocument xml = LoadXmlPart(wsPart);
					XmlNamespaceManager ns = new XmlNamespaceManager(xml.NameTable);
					string sNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
					ns.AddNamespace("s", sNs);
					XmlNode sheetData = xml.SelectSingleNode("/s:worksheet/s:sheetData", ns);
					if (sheetData == null) continue;

					foreach (CellEdit ed in kv.Value)
					{
						int rowNum = ParseRowNumber(ed.CellRef);
						if (rowNum <= 0) continue;

						XmlNode rowNode = sheetData.SelectSingleNode("s:row[@r='" + rowNum + "']", ns);
						if (rowNode == null)
						{
							XmlElement newRow = xml.CreateElement("row", sNs);
							newRow.SetAttribute("r", rowNum.ToString(CultureInfo.InvariantCulture));
							rowNode = sheetData.AppendChild(newRow);
						}

						XmlNode cellNode = rowNode.SelectSingleNode("s:c[@r='" + ed.CellRef + "']", ns);
						if (cellNode == null)
						{
							XmlElement newCell = xml.CreateElement("c", sNs);
							newCell.SetAttribute("r", ed.CellRef);
							cellNode = rowNode.AppendChild(newCell);
						}

						XmlElement cElem = (XmlElement)cellNode;
						cElem.RemoveAll();
						cElem.SetAttribute("r", ed.CellRef);

						string raw = (ed.Value ?? "").Trim();
						double numVal = 0;
						if (raw.StartsWith("=", StringComparison.Ordinal) && raw.Length > 1)
						{
							XmlElement f = xml.CreateElement("f", sNs);
							f.InnerText = raw.Substring(1);
							cElem.AppendChild(f);
						}
						else if (raw.Length > 0 && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out numVal) && (!raw.StartsWith("0", StringComparison.Ordinal) || raw == "0" || raw.StartsWith("0.", StringComparison.Ordinal)))
						{
							XmlElement v = xml.CreateElement("v", sNs);
							v.InnerText = numVal.ToString(CultureInfo.InvariantCulture);
							cElem.AppendChild(v);
						}
						else
						{
							cElem.SetAttribute("t", "inlineStr");
							XmlElement isElem = xml.CreateElement("is", sNs);
							XmlElement tElem = xml.CreateElement("t", sNs);
							tElem.SetAttribute("space", "http://www.w3.org/XML/1998/namespace", "preserve");
							tElem.InnerText = raw;
							isElem.AppendChild(tElem);
							cElem.AppendChild(isElem);
						}
					}

					using (Stream ws = wsPart.GetStream(FileMode.Create, FileAccess.Write))
					{
						xml.Save(ws);
					}
				}
			}
		}

		public static string ReadXlsxAsMarkdown(string xlsxPath)
		{
			using (Package pkg = Package.Open(xlsxPath, FileMode.Open, FileAccess.Read, FileShare.Read))
			{
				List<string> sharedStrings = LoadSharedStrings(pkg);
				List<KeyValuePair<string, string>> sheets = LoadWorkbookSheets(pkg);
				StringBuilder sb = new StringBuilder();
				foreach (KeyValuePair<string, string> sheet in sheets)
				{
					string partPath = sheet.Value.StartsWith("/", StringComparison.Ordinal) ? sheet.Value : ("/xl/" + sheet.Value.TrimStart('/'));
					Uri uri = new Uri(partPath, UriKind.Relative);
					if (!pkg.PartExists(uri)) continue;

					sb.Append("## 工作表：").Append(sheet.Key).AppendLine();
					List<int> rowNumbers;
					List<List<string>> rows = ReadWorksheetRows(pkg.GetPart(uri), sharedStrings, out rowNumbers);
					if (rows.Count == 0)
					{
						sb.AppendLine("（空工作表）");
						continue;
					}
					int maxCols = 0;
					foreach (List<string> r in rows)
					{
						if (r.Count > maxCols) maxCols = r.Count;
					}
					if (maxCols == 0) continue;

					// 打印列标（A, B, C...）和行号，方便模型做单元格级 edit_xlsx 修改
					sb.Append("| 行/列 |");
					for (int c = 0; c < maxCols; c++) sb.Append(' ').Append(ColumnName(c)).Append(" |");
					sb.AppendLine();
					sb.Append("| --- |");
					for (int c = 0; c < maxCols; c++) sb.Append(" --- |");
					sb.AppendLine();

					int limitRows = Math.Min(rows.Count, 120);
					for (int r = 0; r < limitRows; r++)
					{
						sb.Append("| ").Append(rowNumbers[r]).Append(" |");
						for (int c = 0; c < maxCols; c++)
						{
							string val = (c < rows[r].Count) ? rows[r][c] : "";
							sb.Append(' ').Append(val.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ")).Append(" |");
						}
						sb.AppendLine();
					}
					if (rows.Count > limitRows)
					{
						sb.AppendLine("...（共 " + rows.Count + " 行，已截取前 " + limitRows + " 行）");
					}
					sb.AppendLine();
				}
				string result = sb.ToString().Trim();
				if (result.Length == 0) throw new InvalidOperationException("Excel 工作簿中没有可读数据。");
				return result;
			}
		}

		public static void ExportMarkdownTablesToXlsx(string markdown, string outPath)
		{
			List<List<string>> rows = ExtractFirstOrAllTableRows(markdown);
			if (rows.Count == 0)
			{
				rows = new List<List<string>>();
				rows.Add(new List<string> { "内容" });
				string[] lines = (markdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
				foreach (string line in lines)
				{
					string t = StripInlineMd(line).Trim();
					if (t.Length > 0 && !t.StartsWith("```", StringComparison.Ordinal)) rows.Add(new List<string> { t });
				}
			}
			WriteSimpleXlsx(outPath, "AiDesk报表", rows);
		}

		public static void WriteSimpleXlsx(string outPath, string sheetName, List<List<string>> rows)
		{
			EnsureParentDir(outPath);
			if (File.Exists(outPath)) File.Delete(outPath);
			string safeSheet = string.IsNullOrWhiteSpace(sheetName) ? "Sheet1" : sheetName.Trim();
			if (safeSheet.Length > 31) safeSheet = safeSheet.Substring(0, 31);

			StringBuilder sheetData = new StringBuilder();
			for (int r = 0; r < rows.Count; r++)
			{
				int rowNum = r + 1;
				sheetData.Append("<row r=\"").Append(rowNum).Append("\">");
				List<string> row = rows[r];
				for (int c = 0; c < row.Count; c++)
				{
					string cellRef = ColumnName(c) + rowNum;
					string raw = (row[c] ?? "").Trim();
					if (raw.StartsWith("=", StringComparison.Ordinal) && raw.Length > 1)
					{
						sheetData.Append("<c r=\"").Append(cellRef).Append("\"><f>")
							.Append(XmlEscape(raw.Substring(1))).Append("</f></c>");
					}
					else
					{
						double numVal = 0;
						bool isNumeric = raw.Length > 0 && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out numVal) && (!raw.StartsWith("0", StringComparison.Ordinal) || raw == "0" || raw.StartsWith("0.", StringComparison.Ordinal));
						if (isNumeric)
						{
							sheetData.Append("<c r=\"").Append(cellRef).Append("\"><v>")
								.Append(numVal.ToString(CultureInfo.InvariantCulture)).Append("</v></c>");
						}
						else
						{
							sheetData.Append("<c r=\"").Append(cellRef).Append("\" t=\"inlineStr\"><is><t xml:space=\"preserve\">")
								.Append(XmlEscape(raw)).Append("</t></is></c>");
						}
					}
				}
				sheetData.Append("</row>");
			}

			string workbookXml =
				"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
				"<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
				"<sheets><sheet name=\"" + XmlEscape(safeSheet) + "\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>";

			string sheetXml =
				"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
				"<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
				"<sheetData>" + sheetData.ToString() + "</sheetData></worksheet>";

			string stylesXml =
				"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
				"<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
				"<fonts count=\"1\"><font><sz val=\"11\"/><name val=\"Microsoft YaHei\"/></font></fonts>" +
				"<fills count=\"1\"><fill><patternFill patternType=\"none\"/></fill></fills>" +
				"<borders count=\"1\"><border/></borders>" +
				"<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
				"<cellXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/></cellXfs>" +
				"</styleSheet>";

			using (Package pkg = Package.Open(outPath, FileMode.Create))
			{
				PackagePart wbPart = pkg.CreatePart(new Uri("/xl/workbook.xml", UriKind.Relative), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
				WriteUtf8Part(wbPart, workbookXml);
				pkg.CreateRelationship(wbPart.Uri, TargetMode.Internal, RelOfficeDoc, "rId1");

				PackagePart wsPart = pkg.CreatePart(new Uri("/xl/worksheets/sheet1.xml", UriKind.Relative), "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
				WriteUtf8Part(wsPart, sheetXml);
				wbPart.CreateRelationship(new Uri("worksheets/sheet1.xml", UriKind.Relative), TargetMode.Internal, RelWorksheet, "rId1");

				PackagePart stPart = pkg.CreatePart(new Uri("/xl/styles.xml", UriKind.Relative), "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
				WriteUtf8Part(stPart, stylesXml);
				wbPart.CreateRelationship(new Uri("styles.xml", UriKind.Relative), TargetMode.Internal, RelStyles, "rId2");
			}
		}

		private static List<string> LoadSharedStrings(Package pkg)
		{
			List<string> list = new List<string>();
			Uri uri = new Uri("/xl/sharedStrings.xml", UriKind.Relative);
			if (!pkg.PartExists(uri)) return list;
			XmlDocument xml = LoadXmlPart(pkg.GetPart(uri));
			XmlNamespaceManager ns = new XmlNamespaceManager(xml.NameTable);
			ns.AddNamespace("s", "http://schemas.openxmlformats.org/spreadsheetml/2006/main");
			XmlNodeList sis = xml.SelectNodes("/s:sst/s:si", ns);
			if (sis != null)
			{
				foreach (XmlNode si in sis)
				{
					StringBuilder sb = new StringBuilder();
					XmlNodeList ts = si.SelectNodes(".//s:t", ns);
					if (ts != null) foreach (XmlNode t in ts) sb.Append(t.InnerText);
					list.Add(sb.ToString());
				}
			}
			return list;
		}

		private static List<KeyValuePair<string, string>> LoadWorkbookSheets(Package pkg)
		{
			List<KeyValuePair<string, string>> result = new List<KeyValuePair<string, string>>();
			Uri wbUri = new Uri("/xl/workbook.xml", UriKind.Relative);
			if (!pkg.PartExists(wbUri)) return result;
			PackagePart wbPart = pkg.GetPart(wbUri);
			Dictionary<string, string> relMap = new Dictionary<string, string>();
			foreach (PackageRelationship rel in wbPart.GetRelationships()) relMap[rel.Id] = rel.TargetUri.ToString();
			XmlDocument xml = LoadXmlPart(wbPart);
			XmlNamespaceManager ns = new XmlNamespaceManager(xml.NameTable);
			ns.AddNamespace("s", "http://schemas.openxmlformats.org/spreadsheetml/2006/main");
			ns.AddNamespace("r", "http://schemas.openxmlformats.org/officeDocument/2006/relationships");
			XmlNodeList sheets = xml.SelectNodes("/s:workbook/s:sheets/s:sheet", ns);
			if (sheets != null)
			{
				foreach (XmlNode sheet in sheets)
				{
					string name = sheet.Attributes["name"] != null ? sheet.Attributes["name"].Value : "Sheet";
					XmlAttribute ridAttr = sheet.Attributes["r:id"] ?? sheet.Attributes["id"];
					string rid = ridAttr != null ? ridAttr.Value : null;
					if (!string.IsNullOrEmpty(rid) && relMap.ContainsKey(rid)) result.Add(new KeyValuePair<string, string>(name, relMap[rid]));
				}
			}
			return result;
		}

		private static List<List<string>> ReadWorksheetRows(PackagePart wsPart, List<string> sharedStrings, out List<int> rowNumbers)
		{
			rowNumbers = new List<int>();
			List<List<string>> rows = new List<List<string>>();
			XmlDocument xml = LoadXmlPart(wsPart);
			XmlNamespaceManager ns = new XmlNamespaceManager(xml.NameTable);
			ns.AddNamespace("s", "http://schemas.openxmlformats.org/spreadsheetml/2006/main");
			XmlNodeList rowNodes = xml.SelectNodes("/s:worksheet/s:sheetData/s:row", ns);
			if (rowNodes == null) return rows;
			int rowNumber = 0;
			foreach (XmlNode rowNode in rowNodes)
			{
				int explicitNumber;
				rowNumber = int.TryParse(((XmlElement)rowNode).GetAttribute("r"), out explicitNumber) && explicitNumber > 0
					? explicitNumber : rowNumber + 1;
				List<string> row = new List<string>();
				XmlNodeList cells = rowNode.SelectNodes("s:c", ns);
				if (cells != null)
				{
					foreach (XmlNode cell in cells)
					{
						string refStr = cell.Attributes["r"] != null ? cell.Attributes["r"].Value : "";
						int colIdx = ParseColumnIndex(refStr);
						if (colIdx < 0) colIdx = row.Count;
						while (row.Count <= colIdx) row.Add("");

						string tAttr = cell.Attributes["t"] != null ? cell.Attributes["t"].Value : "";
						XmlNode fNode = cell.SelectSingleNode("s:f", ns);
						XmlNode vNode = cell.SelectSingleNode("s:v", ns);
						XmlNode isNode = cell.SelectSingleNode("s:is/s:t", ns);
						string val = "";
						if (tAttr == "s" && vNode != null)
						{
							int idx;
							if (int.TryParse(vNode.InnerText, out idx) && idx >= 0 && idx < sharedStrings.Count) val = sharedStrings[idx];
						}
						else if (tAttr == "inlineStr" && isNode != null) val = isNode.InnerText;
						else if (vNode != null) val = vNode.InnerText;
						else if (fNode != null) val = "=" + fNode.InnerText;
						row[colIdx] = val;
					}
				}
				if (row.Exists(delegate(string s) { return !string.IsNullOrWhiteSpace(s); }))
				{
					rows.Add(row);
					rowNumbers.Add(rowNumber);
				}
			}
			return rows;
		}

		// =========================================================================
		// 3. POWERPOINT (.pptx) 读取、精确修改与生成
		// =========================================================================

		internal sealed class SlideEdit
		{
			public int SlideIndex { get; set; }
			public int BoxIndex { get; set; }
			public string Text { get; set; }
		}

		public static void ApplyPptxPatch(string srcPath, string dstPath, List<SlideEdit> edits, List<KeyValuePair<string, List<string>>> addSlides)
		{
			EnsureParentDir(dstPath);
			File.Copy(srcPath, dstPath, true);
			using (Package pkg = Package.Open(dstPath, FileMode.Open, FileAccess.ReadWrite))
			{
				Uri presUri = new Uri("/ppt/presentation.xml", UriKind.Relative);
				if (!pkg.PartExists(presUri)) throw new InvalidOperationException("无效的 PowerPoint 文档。");
				PackagePart presPart = pkg.GetPart(presUri);
				Dictionary<string, string> relMap = new Dictionary<string, string>();
				int maxRidNum = 1;
				foreach (PackageRelationship rel in presPart.GetRelationships())
				{
					relMap[rel.Id] = rel.TargetUri.ToString();
					if (rel.Id.StartsWith("rId", StringComparison.Ordinal))
					{
						int rn;
						if (int.TryParse(rel.Id.Substring(3), out rn) && rn > maxRidNum) maxRidNum = rn;
					}
				}

				XmlDocument presXml = LoadXmlPart(presPart);
				XmlNamespaceManager pns = new XmlNamespaceManager(presXml.NameTable);
				string pNsUri = "http://schemas.openxmlformats.org/presentationml/2006/main";
				string rNsUri = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
				string aNsUri = "http://schemas.openxmlformats.org/drawingml/2006/main";
				pns.AddNamespace("p", pNsUri);
				pns.AddNamespace("r", rNsUri);
				XmlNodeList sldIds = presXml.SelectNodes("/p:presentation/p:sldIdLst/p:sldId", pns);

				List<string> slidePartPaths = new List<string>();
				uint maxSldId = 256;
				if (sldIds != null)
				{
					foreach (XmlNode sldId in sldIds)
					{
						if (sldId.Attributes["id"] != null)
						{
							uint sid;
							if (uint.TryParse(sldId.Attributes["id"].Value, out sid) && sid >= maxSldId) maxSldId = sid + 1;
						}
						XmlAttribute ridAttr = sldId.Attributes["r:id"] ?? sldId.Attributes["id"];
						string rid = ridAttr != null ? ridAttr.Value : null;
						if (!string.IsNullOrEmpty(rid) && relMap.ContainsKey(rid))
						{
							string t = relMap[rid];
							slidePartPaths.Add(t.StartsWith("/", StringComparison.Ordinal) ? t : ("/ppt/" + t.TrimStart('/')));
						}
					}
				}

				if (edits != null)
				{
					foreach (SlideEdit ed in edits)
					{
						int idx = ed.SlideIndex - 1;
						if (idx < 0 || idx >= slidePartPaths.Count) continue;
						Uri sldUri = new Uri(slidePartPaths[idx], UriKind.Relative);
						if (!pkg.PartExists(sldUri)) continue;
						PackagePart sldPart = pkg.GetPart(sldUri);
						XmlDocument sldXml = LoadXmlPart(sldPart);
						XmlNamespaceManager sns = new XmlNamespaceManager(sldXml.NameTable);
						sns.AddNamespace("p", pNsUri);
						sns.AddNamespace("a", aNsUri);
						XmlNodeList txBodies = sldXml.SelectNodes(".//p:sp/p:txBody", sns);
						if (txBodies != null && ed.BoxIndex >= 1 && ed.BoxIndex <= txBodies.Count)
						{
							XmlNode txBody = txBodies[ed.BoxIndex - 1];
							XmlNode firstRPr = txBody.SelectSingleNode(".//a:r/a:rPr", sns);
							for (int k = txBody.ChildNodes.Count - 1; k >= 0; k--)
							{
								if (txBody.ChildNodes[k].LocalName == "p") txBody.RemoveChild(txBody.ChildNodes[k]);
							}
							foreach (string line in (ed.Text ?? "").Replace("\r\n", "\n").Split('\n'))
							{
								XmlElement ap = sldXml.CreateElement("a", "p", aNsUri);
								XmlElement ar = sldXml.CreateElement("a", "r", aNsUri);
								if (firstRPr != null) ar.AppendChild(firstRPr.CloneNode(true));
								XmlElement at = sldXml.CreateElement("a", "t", aNsUri);
								at.InnerText = line;
								ar.AppendChild(at);
								ap.AppendChild(ar);
								txBody.AppendChild(ap);
							}
							using (Stream ws = sldPart.GetStream(FileMode.Create, FileAccess.Write))
							{
								sldXml.Save(ws);
							}
						}
					}
				}

				if (addSlides != null && addSlides.Count > 0)
				{
					XmlNode sldIdLst = presXml.SelectSingleNode("/p:presentation/p:sldIdLst", pns);
					string layoutRelTarget = "../slideLayouts/slideLayout1.xml";
					if (slidePartPaths.Count > 0 && pkg.PartExists(new Uri(slidePartPaths[0], UriKind.Relative)))
					{
						foreach (PackageRelationship sr in pkg.GetPart(new Uri(slidePartPaths[0], UriKind.Relative)).GetRelationshipsByType(RelSlideLayout))
						{
							layoutRelTarget = sr.TargetUri.ToString();
							break;
						}
					}
					int nextSlideFileNum = slidePartPaths.Count + 1;
					foreach (KeyValuePair<string, List<string>> ns in addSlides)
					{
						while (pkg.PartExists(new Uri("/ppt/slides/slide" + nextSlideFileNum + ".xml", UriKind.Relative))) nextSlideFileNum++;
						Uri newUri = new Uri("/ppt/slides/slide" + nextSlideFileNum + ".xml", UriKind.Relative);
						PackagePart newPart = pkg.CreatePart(newUri, "application/vnd.openxmlformats-officedocument.presentationml.slide+xml");
						WriteUtf8Part(newPart, BuildSlideXml(ns.Key, ns.Value, false));
						newPart.CreateRelationship(new Uri(layoutRelTarget, UriKind.Relative), TargetMode.Internal, RelSlideLayout, "rId1");

						maxRidNum++;
						string newRid = "rId" + maxRidNum;
						presPart.CreateRelationship(new Uri("slides/slide" + nextSlideFileNum + ".xml", UriKind.Relative), TargetMode.Internal, RelSlide, newRid);
						XmlElement sldIdElem = presXml.CreateElement("p", "sldId", pNsUri);
						sldIdElem.SetAttribute("id", (maxSldId++).ToString(CultureInfo.InvariantCulture));
						XmlAttribute rAttr = presXml.CreateAttribute("r", "id", rNsUri);
						rAttr.Value = newRid;
						sldIdElem.Attributes.Append(rAttr);
						sldIdLst.AppendChild(sldIdElem);
						nextSlideFileNum++;
					}
					using (Stream ws = presPart.GetStream(FileMode.Create, FileAccess.Write))
					{
						presXml.Save(ws);
					}
				}
			}
		}

		public static string ReadPptxAsMarkdown(string pptxPath)
		{
			using (Package pkg = Package.Open(pptxPath, FileMode.Open, FileAccess.Read, FileShare.Read))
			{
				Uri presUri = new Uri("/ppt/presentation.xml", UriKind.Relative);
				if (!pkg.PartExists(presUri)) throw new InvalidOperationException("无效的 PowerPoint 文档。");
				PackagePart presPart = pkg.GetPart(presUri);
				Dictionary<string, string> relMap = new Dictionary<string, string>();
				foreach (PackageRelationship rel in presPart.GetRelationships()) relMap[rel.Id] = rel.TargetUri.ToString();
				XmlDocument presXml = LoadXmlPart(presPart);
				XmlNamespaceManager pns = new XmlNamespaceManager(presXml.NameTable);
				pns.AddNamespace("p", "http://schemas.openxmlformats.org/presentationml/2006/main");
				pns.AddNamespace("r", "http://schemas.openxmlformats.org/officeDocument/2006/relationships");
				XmlNodeList sldIds = presXml.SelectNodes("/p:presentation/p:sldIdLst/p:sldId", pns);

				StringBuilder sb = new StringBuilder();
				int slideNum = 0;
				if (sldIds != null)
				{
					foreach (XmlNode sldId in sldIds)
					{
						slideNum++;
						XmlAttribute ridAttr = sldId.Attributes["r:id"] ?? sldId.Attributes["id"];
						string rid = ridAttr != null ? ridAttr.Value : null;
						if (string.IsNullOrEmpty(rid) || !relMap.ContainsKey(rid)) continue;
						string target = relMap[rid];
						string partPath = target.StartsWith("/", StringComparison.Ordinal) ? target : ("/ppt/" + target.TrimStart('/'));
						Uri sldUri = new Uri(partPath, UriKind.Relative);
						if (!pkg.PartExists(sldUri)) continue;

						XmlDocument sldXml = LoadXmlPart(pkg.GetPart(sldUri));
						XmlNamespaceManager sns = new XmlNamespaceManager(sldXml.NameTable);
						sns.AddNamespace("p", "http://schemas.openxmlformats.org/presentationml/2006/main");
						sns.AddNamespace("a", "http://schemas.openxmlformats.org/drawingml/2006/main");
						XmlNodeList txBodies = sldXml.SelectNodes(".//p:sp/p:txBody", sns);
						sb.Append("## 第 ").Append(slideNum).AppendLine(" 页");
						if (txBodies != null)
						{
							for (int bi = 0; bi < txBodies.Count; bi++)
							{
								XmlNodeList paras = txBodies[bi].SelectNodes(".//a:p", sns);
								StringBuilder boxTxt = new StringBuilder();
								if (paras != null)
								{
									foreach (XmlNode p in paras)
									{
										StringBuilder pText = new StringBuilder();
										XmlNodeList ts = p.SelectNodes(".//a:t", sns);
										if (ts != null) foreach (XmlNode t in ts) pText.Append(t.InnerText);
										string line = pText.ToString().Trim();
										if (line.Length > 0)
										{
											if (boxTxt.Length > 0) boxTxt.Append(" / ");
											boxTxt.Append(line);
										}
									}
								}
								if (boxTxt.Length > 0)
								{
									sb.Append("[Box ").Append(bi + 1).Append("] ").AppendLine(boxTxt.ToString());
								}
							}
						}
						// v2.8.0: 提取幻灯片内表格与演讲者备注（Notes），避免遗漏关键信息
						XmlNodeList tblNodes = sldXml.SelectNodes(".//a:tbl", sns);
						if (tblNodes != null)
						{
							foreach (XmlNode tbl in tblNodes)
							{
								XmlNodeList trs = tbl.SelectNodes("./a:tr", sns);
								if (trs == null) continue;
								for (int ri = 0; ri < trs.Count; ri++)
								{
									XmlNodeList tcs = trs[ri].SelectNodes("./a:tc", sns);
									if (tcs == null || tcs.Count == 0) continue;
									List<string> cells = new List<string>();
									foreach (XmlNode tc in tcs)
									{
										StringBuilder cellSb = new StringBuilder();
										XmlNodeList ts = tc.SelectNodes(".//a:t", sns);
										if (ts != null) foreach (XmlNode t in ts) cellSb.Append(t.InnerText);
										cells.Add(cellSb.ToString().Trim().Replace("|", "\\|"));
									}
									sb.Append("| ").Append(string.Join(" | ", cells.ToArray())).AppendLine(" |");
									if (ri == 0)
									{
										string[] seps = new string[cells.Count];
										for (int si = 0; si < seps.Length; si++) seps[si] = "---";
										sb.Append("| ").Append(string.Join(" | ", seps)).AppendLine(" |");
									}
								}
							}
						}
						try
						{
							PackagePart sldPart = pkg.GetPart(sldUri);
							foreach (PackageRelationship srel in sldPart.GetRelationships())
							{
								if (srel.RelationshipType != null && srel.RelationshipType.IndexOf("notesSlide", StringComparison.OrdinalIgnoreCase) >= 0)
								{
									Uri noteUri = PackUriHelper.ResolvePartUri(sldUri, srel.TargetUri);
									if (pkg.PartExists(noteUri))
									{
										XmlDocument noteXml = LoadXmlPart(pkg.GetPart(noteUri));
										XmlNodeList nts = noteXml.SelectNodes(".//a:t", sns);
										StringBuilder noteSb = new StringBuilder();
										if (nts != null) foreach (XmlNode t in nts) noteSb.Append(t.InnerText);
										string noteText = noteSb.ToString().Trim();
										bool allDigits = noteText.Length > 0;
										for (int ni = 0; ni < noteText.Length; ni++)
										{
											if (!char.IsDigit(noteText[ni])) { allDigits = false; break; }
										}
										if (noteText.Length > 0 && !allDigits)
										{
											sb.Append("[备注] ").AppendLine(noteText);
										}
									}
								}
							}
						}
						catch
						{
						}
						sb.AppendLine();
					}
				}
				string res = sb.ToString().Trim();
				if (res.Length == 0) throw new InvalidOperationException("PPT 中没有识别到可读文字。");
				return res;
			}
		}

		public static void ExportOutlineToPptx(string deckTitle, string markdown, string outPath)
		{
			List<KeyValuePair<string, List<string>>> slides = ParseMarkdownToSlides(deckTitle, markdown);
			WriteSlidesToPptx(deckTitle, slides, outPath);
		}

		public static void WriteSlidesToPptx(string deckTitle, List<KeyValuePair<string, List<string>>> slides, string outPath)
		{
			EnsureParentDir(outPath);
			if (File.Exists(outPath)) File.Delete(outPath);
			if (slides == null || slides.Count == 0)
			{
				slides = new List<KeyValuePair<string, List<string>>> {
					new KeyValuePair<string, List<string>>(string.IsNullOrWhiteSpace(deckTitle) ? "AiDesk 演示文稿" : deckTitle, new List<string> { "（无内容）" })
				};
			}

			string themeXml =
				"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
				"<a:theme xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" name=\"AiDeskTheme\">" +
				"<a:themeElements>" +
				"<a:clrScheme name=\"AiDesk\"><a:dk1><a:sysClr val=\"windowText\" lastClr=\"000000\"/></a:dk1><a:lt1><a:sysClr val=\"window\" lastClr=\"FFFFFF\"/></a:lt1>" +
				"<a:dk2><a:srgbClr val=\"1F3A68\"/></a:dk2><a:lt2><a:srgbClr val=\"F5F6F8\"/></a:lt2>" +
				"<a:accent1><a:srgbClr val=\"2458C1\"/></a:accent1><a:accent2><a:srgbClr val=\"4472C4\"/></a:accent2>" +
				"<a:accent3><a:srgbClr val=\"ED7D31\"/></a:accent3><a:accent4><a:srgbClr val=\"A5A5A5\"/></a:accent4>" +
				"<a:accent5><a:srgbClr val=\"FFC000\"/></a:accent5><a:accent6><a:srgbClr val=\"70AD47\"/></a:accent6>" +
				"<a:hlink><a:srgbClr val=\"0563C1\"/></a:hlink><a:folHlink><a:srgbClr val=\"954F72\"/></a:folHlink></a:clrScheme>" +
				"<a:fontScheme name=\"AiDesk\"><a:majorFont><a:latin typeface=\"Microsoft YaHei\"/><a:ea typeface=\"Microsoft YaHei\"/><a:cs typeface=\"Microsoft YaHei\"/></a:majorFont>" +
				"<a:minorFont><a:latin typeface=\"Microsoft YaHei\"/><a:ea typeface=\"Microsoft YaHei\"/><a:cs typeface=\"Microsoft YaHei\"/></a:minorFont></a:fontScheme>" +
				"<a:fmtScheme name=\"AiDesk\"><a:fillStyleLst><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:fillStyleLst>" +
				"<a:lnStyleLst><a:ln w=\"9525\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln></a:lnStyleLst>" +
				"<a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst>" +
				"<a:bgFillStyleLst><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:bgFillStyleLst></a:fmtScheme>" +
				"</a:themeElements></a:theme>";

			string masterXml =
				"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
				"<p:sldMaster xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\">" +
				"<p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/></p:spTree></p:cSld>" +
				"<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>" +
				"<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst></p:sldMaster>";

			string layoutXml =
				"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
				"<p:sldLayout xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" type=\"blank\">" +
				"<p:cSld name=\"Blank\"><p:spTree><p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/></p:spTree></p:cSld></p:sldLayout>";

			using (Package pkg = Package.Open(outPath, FileMode.Create))
			{
				StringBuilder sldIdLst = new StringBuilder();
				for (int i = 0; i < slides.Count; i++)
				{
					sldIdLst.Append("<p:sldId id=\"").Append(256 + i).Append("\" r:id=\"rId").Append(i + 2).Append("\"/>");
				}

				string presXml =
					"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
					"<p:presentation xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\">" +
					"<p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rId1\"/></p:sldMasterIdLst>" +
					"<p:sldIdLst>" + sldIdLst.ToString() + "</p:sldIdLst>" +
					"<p:sldSz cx=\"12192000\" cy=\"6858000\" type=\"screen16x9\"/>" +
					"<p:notesSz cx=\"6858000\" cy=\"9144000\"/>" +
					"</p:presentation>";

				PackagePart presPart = pkg.CreatePart(new Uri("/ppt/presentation.xml", UriKind.Relative), "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml");
				WriteUtf8Part(presPart, presXml);
				pkg.CreateRelationship(presPart.Uri, TargetMode.Internal, RelOfficeDoc, "rId1");

				PackagePart masterPart = pkg.CreatePart(new Uri("/ppt/slideMasters/slideMaster1.xml", UriKind.Relative), "application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml");
				WriteUtf8Part(masterPart, masterXml);
				presPart.CreateRelationship(new Uri("slideMasters/slideMaster1.xml", UriKind.Relative), TargetMode.Internal, RelSlideMaster, "rId1");

				PackagePart layoutPart = pkg.CreatePart(new Uri("/ppt/slideLayouts/slideLayout1.xml", UriKind.Relative), "application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml");
				WriteUtf8Part(layoutPart, layoutXml);
				masterPart.CreateRelationship(new Uri("../slideLayouts/slideLayout1.xml", UriKind.Relative), TargetMode.Internal, RelSlideLayout, "rId1");
				layoutPart.CreateRelationship(new Uri("../slideMasters/slideMaster1.xml", UriKind.Relative), TargetMode.Internal, RelSlideMaster, "rId1");

				PackagePart themePart = pkg.CreatePart(new Uri("/ppt/theme/theme1.xml", UriKind.Relative), "application/vnd.openxmlformats-officedocument.theme+xml");
				WriteUtf8Part(themePart, themeXml);
				masterPart.CreateRelationship(new Uri("../theme/theme1.xml", UriKind.Relative), TargetMode.Internal, RelTheme, "rId2");

				for (int i = 0; i < slides.Count; i++)
				{
					int num = i + 1;
					string slideXml = BuildSlideXml(slides[i].Key, slides[i].Value, i == 0);
					PackagePart sldPart = pkg.CreatePart(new Uri("/ppt/slides/slide" + num + ".xml", UriKind.Relative), "application/vnd.openxmlformats-officedocument.presentationml.slide+xml");
					WriteUtf8Part(sldPart, slideXml);
					presPart.CreateRelationship(new Uri("slides/slide" + num + ".xml", UriKind.Relative), TargetMode.Internal, RelSlide, "rId" + (num + 1));
					sldPart.CreateRelationship(new Uri("../slideLayouts/slideLayout1.xml", UriKind.Relative), TargetMode.Internal, RelSlideLayout, "rId1");
				}
			}
		}

		private static string BuildSlideXml(string title, List<string> bullets, bool isCover)
		{
			StringBuilder bodyParas = new StringBuilder();
			foreach (string b in bullets)
			{
				bodyParas.Append("<a:p><a:pPr marL=\"228600\" indent=\"-228600\"/><a:r><a:rPr lang=\"zh-CN\" sz=\"2000\"><a:solidFill><a:srgbClr val=\"23272D\"/></a:solidFill><a:latin typeface=\"Microsoft YaHei\"/><a:ea typeface=\"Microsoft YaHei\"/></a:rPr><a:t>")
					.Append(XmlEscape("• " + b)).Append("</a:t></a:r></a:p>");
			}
			if (bodyParas.Length == 0)
			{
				bodyParas.Append("<a:p><a:endParaRPr lang=\"zh-CN\"/></a:p>");
			}

			string titleY = isCover ? "2000000" : "450000";
			string titleSz = isCover ? "3600" : "2800";
			string bodyY = isCover ? "3400000" : "1450000";

			return
				"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
				"<p:sld xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\">" +
				"<p:cSld><p:spTree>" +
				"<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>" +
				"<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Title\"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>" +
				"<p:spPr><a:xfrm><a:off x=\"762000\" y=\"" + titleY + "\"/><a:ext cx=\"10668000\" cy=\"800000\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></p:spPr>" +
				"<p:txBody><a:bodyPr wrap=\"square\"/><a:lstStyle/><a:p><a:r><a:rPr lang=\"zh-CN\" sz=\"" + titleSz + "\" b=\"1\"><a:solidFill><a:srgbClr val=\"1F3A68\"/></a:solidFill><a:latin typeface=\"Microsoft YaHei\"/><a:ea typeface=\"Microsoft YaHei\"/></a:rPr><a:t>" + XmlEscape(title) + "</a:t></a:r></a:p></p:txBody></p:sp>" +
				"<p:sp><p:nvSpPr><p:cNvPr id=\"3\" name=\"Content\"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>" +
				"<p:spPr><a:xfrm><a:off x=\"762000\" y=\"" + bodyY + "\"/><a:ext cx=\"10668000\" cy=\"4800000\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></p:spPr>" +
				"<p:txBody><a:bodyPr wrap=\"square\"/><a:lstStyle/>" + bodyParas.ToString() + "</p:txBody></p:sp>" +
				"</p:spTree></p:cSld></p:sld>";
		}

		private static List<KeyValuePair<string, List<string>>> ParseMarkdownToSlides(string deckTitle, string markdown)
		{
			List<KeyValuePair<string, List<string>>> slides = new List<KeyValuePair<string, List<string>>>();
			string currentTitle = string.IsNullOrWhiteSpace(deckTitle) ? "AiDesk 演示文稿" : deckTitle.Trim();
			List<string> currentBullets = new List<string>();

			string[] lines = (markdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			foreach (string raw in lines)
			{
				string t = raw.Trim();
				if (t.Length == 0 || t.StartsWith("```", StringComparison.Ordinal) || t == "---") continue;
				if (t.StartsWith("# ", StringComparison.Ordinal) || t.StartsWith("## ", StringComparison.Ordinal) || t.StartsWith("### ", StringComparison.Ordinal))
				{
					if (currentBullets.Count > 0 || slides.Count == 0) slides.Add(new KeyValuePair<string, List<string>>(currentTitle, currentBullets));
					currentTitle = StripInlineMd(t.Substring(t.IndexOf(' ') + 1));
					currentBullets = new List<string>();
				}
				else
				{
					string clean = StripInlineMd(t).TrimStart('-', '*', '•', ' ');
					if (clean.Length > 0)
					{
						currentBullets.Add(clean);
						if (currentBullets.Count >= 7)
						{
							slides.Add(new KeyValuePair<string, List<string>>(currentTitle, currentBullets));
							currentTitle = currentTitle + "（续）";
							currentBullets = new List<string>();
						}
					}
				}
			}
			if (currentBullets.Count > 0 || slides.Count == 0) slides.Add(new KeyValuePair<string, List<string>>(currentTitle, currentBullets));
			return slides;
		}

		// =========================================================================
		// 通用辅助方法
		// =========================================================================

		internal static string ConvertWithLibreOffice(string root, string inputPath, string outputDir, string targetFormat, CancellationToken token)
		{
			string loDir = Path.Combine(root, "runtime", "libreoffice", "program");
			string exe = Path.Combine(loDir, "soffice.com");
			if (!File.Exists(exe)) exe = Path.Combine(loDir, "soffice.exe");
			if (!File.Exists(exe)) throw new InvalidOperationException("缺少内置 LibreOffice 转换组件。");
			string profile = Path.Combine(outputDir, "office-profile").Replace("\\", "/");
			ProcessStartInfo psi = new ProcessStartInfo
			{
				FileName = exe,
				Arguments = "-env:UserInstallation=file:///" + profile + " --headless --convert-to " + targetFormat + " --outdir \"" + outputDir + "\" \"" + inputPath + "\"",
				WorkingDirectory = loDir,
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};
			psi.EnvironmentVariables["TEMP"] = outputDir;
			psi.EnvironmentVariables["TMP"] = outputDir;
			psi.EnvironmentVariables["HOME"] = outputDir;
			psi.EnvironmentVariables["USERPROFILE"] = outputDir;
			psi.EnvironmentVariables["SAL_DISABLE_OPENCL"] = "1";
			psi.EnvironmentVariables["SAL_USE_VCLPLUGIN"] = "svp";
			using (ProcessJob job = new ProcessJob())
			using (Process proc = Process.Start(psi))
			{
				if (proc == null) throw new InvalidOperationException("LibreOffice 启动失败。");
				job.Assign(proc);
				var errTask = proc.StandardError.ReadToEndAsync();
				var outTask = proc.StandardOutput.ReadToEndAsync();
				using (token.Register(delegate { try { if (!proc.HasExited) proc.Kill(); } catch { } }))
				{
					proc.WaitForExit();
				}
				token.ThrowIfCancellationRequested();
				string outFile = Path.Combine(outputDir, Path.GetFileNameWithoutExtension(inputPath) + "." + targetFormat);
				if (proc.ExitCode != 0 || !File.Exists(outFile)) throw new InvalidOperationException("文档格式转换失败：" + errTask.GetAwaiter().GetResult());
				return outFile;
			}
		}

		private static string FindSourceByExt(List<string> paths, string ext)
		{
			if (paths == null) return null;
			foreach (string p in paths)
			{
				if (!string.IsNullOrEmpty(p) && File.Exists(p) && string.Equals(Path.GetExtension(p), ext, StringComparison.OrdinalIgnoreCase))
				{
					return p;
				}
			}
			return null;
		}

		private static string BuildEditedPath(string exportDir, string srcPath, string ext)
		{
			string stem = Path.GetFileNameWithoutExtension(srcPath);
			string cand = Path.Combine(exportDir, stem + "-AI修改-" + DateTime.Now.ToString("HHmmss") + ext);
			return cand;
		}

		private static string ResolveSafeOutputPath(string exportDir, string requestedName, string defaultName, string requiredExt)
		{
			string name = string.IsNullOrWhiteSpace(requestedName) ? defaultName : Path.GetFileName(requestedName.Trim());
			foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
			if (!name.EndsWith(requiredExt, StringComparison.OrdinalIgnoreCase)) name += requiredExt;
			return Path.Combine(exportDir, name);
		}

		private static string GetStr(Dictionary<string, object> dict, string key)
		{
			object v;
			if (dict != null && dict.TryGetValue(key, out v) && v != null) return v.ToString();
			return "";
		}

		private static int GetInt(Dictionary<string, object> dict, string key, int fallback)
		{
			object v;
			int parsed;
			if (dict != null && dict.TryGetValue(key, out v) && v != null && int.TryParse(v.ToString(), out parsed)) return parsed;
			return fallback;
		}

		private static List<List<string>> ExtractRowsArray(Dictionary<string, object> dict, string key)
		{
			List<List<string>> res = new List<List<string>>();
			object val;
			if (dict == null || !dict.TryGetValue(key, out val) || !(val is object[])) return res;
			foreach (object rowObj in (object[])val)
			{
				object[] arr = rowObj as object[];
				if (arr == null) continue;
				List<string> row = new List<string>();
				foreach (object cell in arr) row.Add(cell != null ? cell.ToString() : "");
				res.Add(row);
			}
			return res;
		}

		private static List<KeyValuePair<string, List<string>>> ExtractSlidesArray(Dictionary<string, object> dict, string key)
		{
			List<KeyValuePair<string, List<string>>> res = new List<KeyValuePair<string, List<string>>>();
			object val;
			if (dict == null || !dict.TryGetValue(key, out val) || !(val is object[])) return res;
			foreach (object item in (object[])val)
			{
				Dictionary<string, object> s = item as Dictionary<string, object>;
				if (s == null) continue;
				string title = GetStr(s, "title");
				List<string> bullets = new List<string>();
				object bObj;
				if (s.TryGetValue("bullets", out bObj) && bObj is object[])
				{
					foreach (object b in (object[])bObj) if (b != null) bullets.Add(b.ToString());
				}
				res.Add(new KeyValuePair<string, List<string>>(title, bullets));
			}
			return res;
		}

		private static List<List<string>> ExtractFirstOrAllTableRows(string markdown)
		{
			List<string> tableLines = new List<string>();
			string[] lines = (markdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
			foreach (string raw in lines)
			{
				string t = raw.Trim();
				if (t.StartsWith("|", StringComparison.Ordinal) && t.EndsWith("|", StringComparison.Ordinal)) tableLines.Add(t);
				else if (tableLines.Count > 0) break;
			}
			return ParseMarkdownTableRows(tableLines);
		}

		private static List<List<string>> ParseMarkdownTableRows(List<string> lines)
		{
			List<List<string>> rows = new List<List<string>>();
			foreach (string line in lines)
			{
				string[] parts = line.Trim().Trim('|').Split('|');
				bool isSeparator = true;
				List<string> row = new List<string>();
				foreach (string p in parts)
				{
					string cell = p.Trim();
					if (!Regex.IsMatch(cell, @"^:?-{2,}:?$")) isSeparator = false;
					row.Add(cell);
				}
				if (!isSeparator && row.Count > 0) rows.Add(row);
			}
			return rows;
		}

		private static string StripInlineMd(string text)
		{
			if (string.IsNullOrEmpty(text)) return "";
			string s = Regex.Replace(text, @"\*\*(.+?)\*\*", "$1");
			s = Regex.Replace(s, @"`(.+?)`", "$1");
			return s.Trim();
		}

		private static string ColumnName(int index)
		{
			StringBuilder sb = new StringBuilder();
			int n = index;
			while (n >= 0)
			{
				sb.Insert(0, (char)('A' + (n % 26)));
				n = (n / 26) - 1;
			}
			return sb.ToString();
		}

		private static int ParseColumnIndex(string cellRef)
		{
			if (string.IsNullOrEmpty(cellRef)) return -1;
			int col = 0;
			bool found = false;
			for (int i = 0; i < cellRef.Length; i++)
			{
				char ch = char.ToUpperInvariant(cellRef[i]);
				if (ch >= 'A' && ch <= 'Z') { found = true; col = col * 26 + (ch - 'A' + 1); }
				else break;
			}
			return found ? (col - 1) : -1;
		}

		private static int ParseRowNumber(string cellRef)
		{
			if (string.IsNullOrEmpty(cellRef)) return -1;
			int i = 0;
			while (i < cellRef.Length && char.IsLetter(cellRef[i])) i++;
			int row;
			if (i < cellRef.Length && int.TryParse(cellRef.Substring(i), out row)) return row;
			return -1;
		}

		private static XmlDocument LoadXmlPart(PackagePart part)
		{
			XmlDocument xml = new XmlDocument();
			xml.XmlResolver = null;
			using (Stream s = part.GetStream(FileMode.Open, FileAccess.Read)) xml.Load(s);
			return xml;
		}

		private static void WriteUtf8Part(PackagePart part, string content)
		{
			byte[] bytes = new UTF8Encoding(false).GetBytes(content);
			using (Stream s = part.GetStream(FileMode.Create, FileAccess.Write)) s.Write(bytes, 0, bytes.Length);
		}

		private static string XmlEscape(string text)
		{
			if (string.IsNullOrEmpty(text)) return "";
			return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
		}

		// =========================================================================
		// 4. 预览支持：HTML 快速排版预览 + LibreOffice/pypdfium2 高清逐页渲染
		// =========================================================================

		public static string BuildHtmlPreview(string filePath)
		{
			string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
			string title = Path.GetFileName(filePath);
			StringBuilder body = new StringBuilder();

			if (ext == ".xlsx")
			{
				using (Package pkg = Package.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
				{
					List<string> ss = LoadSharedStrings(pkg);
					List<KeyValuePair<string, string>> sheets = LoadWorkbookSheets(pkg);
					foreach (KeyValuePair<string, string> sheet in sheets)
					{
						string partPath = sheet.Value.StartsWith("/", StringComparison.Ordinal) ? sheet.Value : ("/xl/" + sheet.Value.TrimStart('/'));
						Uri uri = new Uri(partPath, UriKind.Relative);
						if (!pkg.PartExists(uri)) continue;
						body.Append("<h2>工作表：").Append(HtmlEsc(sheet.Key)).Append("</h2>");
						List<int> rowNumbers;
						List<List<string>> rows = ReadWorksheetRows(pkg.GetPart(uri), ss, out rowNumbers);
						if (rows.Count == 0) { body.Append("<p class='muted'>（空工作表）</p>"); continue; }
						int maxCols = 0;
						foreach (List<string> r in rows) if (r.Count > maxCols) maxCols = r.Count;
						body.Append("<div class='table-wrap'><table><thead><tr><th></th>");
						for (int c = 0; c < maxCols; c++) body.Append("<th>").Append(ColumnName(c)).Append("</th>");
						body.Append("</tr></thead><tbody>");
						int limit = Math.Min(rows.Count, 200);
						for (int r = 0; r < limit; r++)
						{
							body.Append("<tr><td class='row-idx'>").Append(rowNumbers[r]).Append("</td>");
							for (int c = 0; c < maxCols; c++)
							{
								string val = (c < rows[r].Count) ? rows[r][c] : "";
								string cls = (r == 0) ? " class='hdr-cell'" : "";
								body.Append("<td").Append(cls).Append(">").Append(HtmlEsc(val)).Append("</td>");
							}
							body.Append("</tr>");
						}
						body.Append("</tbody></table></div>");
					}
				}
			}
			else if (ext == ".pptx")
			{
				string md = ReadPptxAsMarkdown(filePath);
				string[] blocks = Regex.Split(md, @"(?m)^## ");
				int slideNo = 0;
				foreach (string blk in blocks)
				{
					string t = blk.Trim();
					if (t.Length == 0) continue;
					slideNo++;
					string[] lines = t.Split('\n');
					body.Append("<div class='slide-card'><div class='slide-badge'>幻灯片 ").Append(slideNo).Append("</div>");
					for (int i = 0; i < lines.Length; i++)
					{
						string ln = lines[i].Trim();
						if (ln.Length == 0) continue;
						if (i == 0) body.Append("<h3>").Append(HtmlEsc(ln)).Append("</h3>");
						else body.Append("<p class='slide-line'>").Append(HtmlEsc(ln)).Append("</p>");
					}
					body.Append("</div>");
				}
			}
			else if (ext == ".docx")
			{
				string md = MinerU.TryExtractDocxFast(filePath) ?? ReadDocxIndexed(filePath) ?? "";
				body.Append("<div class='doc-page'>");
				foreach (string raw in md.Replace("\r\n", "\n").Split('\n'))
				{
					string t = raw.Trim();
					if (t.Length == 0) continue;
					if (t.StartsWith("# ", StringComparison.Ordinal)) body.Append("<h1>").Append(HtmlEsc(t.Substring(2))).Append("</h1>");
					else if (t.StartsWith("## ", StringComparison.Ordinal)) body.Append("<h2>").Append(HtmlEsc(t.Substring(3))).Append("</h2>");
					else if (t.StartsWith("### ", StringComparison.Ordinal)) body.Append("<h3>").Append(HtmlEsc(t.Substring(4))).Append("</h3>");
					else if (t.StartsWith("|", StringComparison.Ordinal)) body.Append("<pre class='tbl-line'>").Append(HtmlEsc(t)).Append("</pre>");
					else body.Append("<p>").Append(HtmlEsc(t)).Append("</p>");
				}
				body.Append("</div>");
			}
			else
			{
				string content = File.Exists(filePath) ? File.ReadAllText(filePath, Encoding.UTF8) : "";
				if (content.Length > 100000) content = content.Substring(0, 100000) + "\n...(已截断)";
				body.Append("<pre class='code-view'>").Append(HtmlEsc(content)).Append("</pre>");
			}

			return "<!DOCTYPE html><html><head><meta charset='utf-8'><meta http-equiv='X-UA-Compatible' content='IE=edge'><title>" + HtmlEsc(title) + "</title>" +
				"<style>" +
				"body{font-family:'Microsoft YaHei UI',sans-serif;background:#f2f4f8;color:#23272d;margin:0;padding:18px;font-size:14px;line-height:1.6;}" +
				"h1{font-size:20px;color:#1f3a68;border-bottom:1px solid #e1e6ef;padding-bottom:6px;}" +
				"h2{font-size:16px;color:#2458c1;margin:14px 0 8px;}" +
				"h3{font-size:15px;color:#1f3a68;margin:4px 0 10px;}" +
				".doc-page{background:#fff;max-width:780px;margin:0 auto;padding:28px 34px;border:1px solid #dce1ea;box-shadow:0 2px 8px rgba(0,0,0,0.05);}" +
				".table-wrap{overflow-x:auto;background:#fff;border:1px solid #d5dce6;margin-bottom:16px;}" +
				"table{border-collapse:collapse;width:100%;font-size:13px;}" +
				"th,td{border:1px solid #d5dce6;padding:6px 10px;text-align:left;white-space:nowrap;}" +
				"th{background:#eef2f8;color:#4a5568;font-weight:bold;text-align:center;}" +
				".row-idx{background:#f7f9fc;color:#718096;text-align:center;width:36px;}" +
				".hdr-cell{background:#f4f7fc;font-weight:bold;}" +
				".slide-card{background:#fff;max-width:760px;margin:0 auto 16px;padding:22px 28px;border:1px solid #d5dce6;border-left:5px solid #2458c1;box-shadow:0 2px 6px rgba(0,0,0,0.04);}" +
				".slide-badge{font-size:11px;color:#2458c1;font-weight:bold;margin-bottom:6px;}" +
				".slide-line{margin:6px 0;}" +
				".code-view{background:#23272d;color:#e8ecf1;padding:16px;border-radius:6px;font-family:Consolas,monospace;font-size:13px;overflow-x:auto;white-space:pre-wrap;}" +
				".tbl-line{margin:2px 0;font-family:Consolas,monospace;font-size:13px;background:#f7f9fc;padding:2px 6px;}" +
				".muted{color:#8892a0;}" +
				"</style></head><body>" + body.ToString() + "</body></html>";
		}

		public static List<string> RenderDocumentPagesToPng(string root, string filePath, string outDir, CancellationToken token)
		{
			Directory.CreateDirectory(outDir);
			string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
			string pdfPath = filePath;
			if (ext != ".pdf")
			{
				pdfPath = ConvertWithLibreOffice(root, filePath, outDir, "pdf", token);
			}

			string pyExe = Path.Combine(root, "runtime", "mineru", "python", "python.exe");
			if (!File.Exists(pyExe)) throw new InvalidOperationException("缺少内置 Python 渲染环境。");

			string script = Path.Combine(outDir, "render_pdf.py");
			File.WriteAllText(script,
				"import sys\n" +
				"from pathlib import Path\n" +
				"import pypdfium2 as pdfium\n" +
				"pdf = pdfium.PdfDocument(sys.argv[1])\n" +
				"out = Path(sys.argv[2])\n" +
				"n = min(len(pdf), 15)\n" +
				"for i in range(n):\n" +
				"    page = pdf[i]\n" +
				"    bmp = page.render(scale=2.0)\n" +
				"    pil = bmp.to_pil()\n" +
				"    pil.save(str(out / f'page_{i+1:03d}.png'))\n",
				new UTF8Encoding(false));

			ProcessStartInfo psi = new ProcessStartInfo
			{
				FileName = pyExe,
				Arguments = "\"" + script + "\" \"" + pdfPath + "\" \"" + outDir + "\"",
				WorkingDirectory = Path.GetDirectoryName(pyExe),
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};
			psi.EnvironmentVariables["PYTHONUTF8"] = "1";
			using (ProcessJob job = new ProcessJob())
			using (Process proc = Process.Start(psi))
			{
				if (proc == null) throw new InvalidOperationException("页面渲染进程启动失败。");
				job.Assign(proc);
				var errTask = proc.StandardError.ReadToEndAsync();
				var outTask = proc.StandardOutput.ReadToEndAsync();
				using (token.Register(delegate { try { if (!proc.HasExited) proc.Kill(); } catch { } }))
				{
					proc.WaitForExit();
				}
				token.ThrowIfCancellationRequested();
				if (proc.ExitCode != 0) throw new InvalidOperationException("PDF 渲染失败：" + errTask.GetAwaiter().GetResult());
			}

			List<string> pages = new List<string>(Directory.GetFiles(outDir, "page_*.png"));
			pages.Sort(StringComparer.OrdinalIgnoreCase);
			return pages;
		}

		private static string HtmlEsc(string text)
		{
			if (string.IsNullOrEmpty(text)) return "";
			return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
		}

		private static void EnsureParentDir(string path)
		{
			string dir = Path.GetDirectoryName(path);
			if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
		}

		private static void TryDeleteDir(string path)
		{
			try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
		}
	}
}
