using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace AiDesk
{
	internal enum UserIntent
	{
		General,
		StrictFormat,
		Quiz,
		CodeFix,
		CrawlerOrCoding,
		DocSummary,
		OfficeEditOrCreate
	}

	internal static class PromptComposer
	{
		public const int MaxContextCharacters = 32000;

		public static string Compose(string question, IEnumerable<PendingAttachment> attachments, out string display)
		{
			return Compose(question, attachments, false, false, out display);
		}

		public static string Compose(string question, IEnumerable<PendingAttachment> attachments, bool allowFailed, out string display)
		{
			return Compose(question, attachments, allowFailed, true, out display);
		}

		public static string Compose(string question, IEnumerable<PendingAttachment> attachments, bool allowFailed, bool allowImages, out string display)
		{
			List<PendingAttachment> list = new List<PendingAttachment>(attachments);
			string text = (question ?? "").Trim();
			if (list.Exists((PendingAttachment a) => a.OcrFailed) || (!allowFailed && list.Exists((PendingAttachment a) => !a.Ready && (!allowImages || !a.IsImage))))
			{
				throw new InvalidOperationException("请先完成图片识别，或移除失败的附件。");
			}
			display = (string.IsNullOrWhiteSpace(text) ? "请解答附件中的题目。" : text);
			foreach (PendingAttachment item in list)
			{
				display = display + "\r\n" + ((item != null) ? item.ToString() : null);
			}
			StringBuilder stringBuilder = new StringBuilder(display);
			foreach (PendingAttachment item2 in list)
			{
				if (!(item2.IsImage && allowImages))
				{
					string bodyText = item2.IsDocument ? CleanOcrText(item2.Text) : (item2.Text ?? "");
					stringBuilder.Append("\r\n\r\n--- ").Append(item2.IsDocument ? "文档识别内容：" : "代码文件：").Append(item2.Name)
						.Append(" ---\r\n")
						.Append(bodyText);
				}
			}
			string prompt = stringBuilder.ToString();
			CheckContextLength(prompt);
			return prompt;
		}

		/// <summary>
		/// 面向单轮推理的上下文感知拼装：
		/// 1. 若纯文本问题本身超过 MaxContextCharacters，仍严格报错保护；
		/// 2. 若附件正文合计超过 MaxContextCharacters 或 targetBudgetChars，则在拼接大字符串前先走纯内存分块召回，
		///    保留完整用户提问并按相关性截取附件证据，彻底消除超 32,000 字附件直接报错拦截的问题。
		/// </summary>
		internal static string ComposeForTurn(string question, IEnumerable<PendingAttachment> attachments, bool allowFailed, bool allowImages, int targetBudgetChars, out string display, out bool attachmentRecalled)
		{
			attachmentRecalled = false;
			List<PendingAttachment> list = new List<PendingAttachment>(attachments);
			string text = (question ?? "").Trim();
			if (list.Exists((PendingAttachment a) => a.OcrFailed) || (!allowFailed && list.Exists((PendingAttachment a) => !a.Ready && (!allowImages || !a.IsImage))))
			{
				throw new InvalidOperationException("请先完成图片识别，或移除失败的附件。");
			}
			if (text.Length > MaxContextCharacters)
			{
				CheckContextLength(text);
			}
			display = (string.IsNullOrWhiteSpace(text) ? "请解答附件中的题目。" : text);
			foreach (PendingAttachment item in list)
			{
				display = display + "\r\n" + ((item != null) ? item.ToString() : null);
			}

			StringBuilder materialBuilder = new StringBuilder();
			foreach (PendingAttachment item2 in list)
			{
				if (!(item2.IsImage && allowImages))
				{
					string bodyText = item2.IsDocument ? CleanOcrText(item2.Text) : (item2.Text ?? "");
					materialBuilder.Append("\r\n\r\n--- ").Append(item2.IsDocument ? "文档识别内容：" : "代码文件：").Append(item2.Name)
						.Append(" ---\r\n")
						.Append(bodyText);
				}
			}

			int cap = Math.Min(MaxContextCharacters, Math.Max(1024, targetBudgetChars > 0 ? targetBudgetChars : MaxContextCharacters));
			if (display.Length + materialBuilder.Length <= MaxContextCharacters)
			{
				return display + materialBuilder.ToString();
			}

			// 超出 32,000 字符上限的附件：前置内存分块召回，保留用户问题完整无损
			string query = string.IsNullOrWhiteSpace(text) ? display : text;
			int recallLimit = Math.Max(512, Math.Min(MaxContextCharacters - display.Length - 200, Math.Max(cap - display.Length - 160, 2400)));
			string materialRaw = materialBuilder.ToString().Trim();
			string recalled = KnowledgeBase.RecallAttachment(materialRaw, query, recallLimit);
			attachmentRecalled = true;
			if (!string.IsNullOrWhiteSpace(recalled))
			{
				return display + "\r\n\r\n" + recalled;
			}
			int safeLen = Math.Min(materialRaw.Length, Math.Max(512, recallLimit));
			return display + "\r\n\r\n[附件超过单次上下文上限，以下为前部节选]\r\n" + materialRaw.Substring(0, safeLen);
		}

		internal static string CleanOcrText(string raw)
		{
			if (string.IsNullOrWhiteSpace(raw))
			{
				return "";
			}
			string s = raw.Replace("\r\n", "\n").Replace('\r', '\n');
			// 压缩超过 2 行的连续空行，节省上下文 Token
			s = Regex.Replace(s, "\n{3,}", "\n\n");
			// 规范化紧邻选项字母后的粘连（如 "A.200 OK B.301" -> 保持可读性）
			s = Regex.Replace(s, @"(?<=\s)([A-D])\.(?=\S)", "$1. ");
			return s.Trim();
		}

		internal static UserIntent ClassifyIntent(bool hasAttachments, string userPrompt)
		{
			string p = (userPrompt ?? "").Trim();

			// 1. 强格式/字数约束优先（防止短指令被其他规则污染而输出长篇大论）
			bool isStrictFormat = p.IndexOf("只回复", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只输出", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("仅回复", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("仅输出", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("严格分", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("不要解释", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("字以内", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("个字", StringComparison.Ordinal) >= 0;
			if (isStrictFormat && !hasAttachments && p.IndexOf("代码", StringComparison.Ordinal) < 0 && p.IndexOf("爬虫", StringComparison.Ordinal) < 0)
			{
				return UserIntent.StrictFormat;
			}

			// 1.5 Office 全家桶生成或修改动作路由（Word / Excel / PPT）
			bool mentionsOffice = p.IndexOf("Word", StringComparison.OrdinalIgnoreCase) >= 0 ||
				p.IndexOf("docx", StringComparison.OrdinalIgnoreCase) >= 0 ||
				p.IndexOf("Excel", StringComparison.OrdinalIgnoreCase) >= 0 ||
				p.IndexOf("xlsx", StringComparison.OrdinalIgnoreCase) >= 0 ||
				p.IndexOf("PPT", StringComparison.OrdinalIgnoreCase) >= 0 ||
				p.IndexOf("pptx", StringComparison.OrdinalIgnoreCase) >= 0 ||
				p.IndexOf("幻灯片", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("表格", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("文档", StringComparison.Ordinal) >= 0;
			bool mentionsEditOrCreate = p.IndexOf("修改", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("更改", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("编辑", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("填空", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("填入", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("更新", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("改写", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("生成", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("制作", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("创建", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("新建", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("做一份", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("做一个", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("写一份", StringComparison.Ordinal) >= 0;
			if (mentionsOffice && mentionsEditOrCreate)
			{
				return UserIntent.OfficeEditOrCreate;
			}

			// 2. 选择题 / 考题判定
			bool isQuiz = p.IndexOf("选项", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("单选", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("多选", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("判断题", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("选择题", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("哪一个", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("有哪些", StringComparison.Ordinal) >= 0 ||
				Regex.IsMatch(p, @"(?m)^\s*[A-D][\.\、\s]");
			if (isQuiz)
			{
				return UserIntent.Quiz;
			}

			// 3. 代码修复 / 报错排查 / 审查
			bool isCodeFix = p.IndexOf("修复", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("改错", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("报错", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("异常", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("审查", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("Bug", StringComparison.OrdinalIgnoreCase) >= 0 ||
				p.IndexOf("Traceback", StringComparison.OrdinalIgnoreCase) >= 0 ||
				p.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0;
			if (isCodeFix)
			{
				return UserIntent.CodeFix;
			}

			// 4. 网页爬虫 / 编写代码 / 脚本生成
			bool isCoding = p.IndexOf("爬虫", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("爬取", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("抓取", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("写一个", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("帮我写", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("编写", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("实现", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("脚本", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("代码", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("```", StringComparison.Ordinal) >= 0;
			if (isCoding)
			{
				return UserIntent.CrawlerOrCoding;
			}

			// 5. 文档总结 / 提炼 / 翻译
			bool isSummary = p.IndexOf("总结", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("概括", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("提炼", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("翻译", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("摘要", StringComparison.Ordinal) >= 0;
			if (isSummary || (hasAttachments && p.IndexOf("题目", StringComparison.Ordinal) < 0 && p.IndexOf("解答", StringComparison.Ordinal) < 0))
			{
				return hasAttachments ? UserIntent.DocSummary : UserIntent.General;
			}

			if (hasAttachments)
			{
				return UserIntent.Quiz;
			}

			return UserIntent.General;
		}

		public static string FixedBaseSystemInstruction()
		{
			return "你是本地离线 AI 助手。紧扣用户意图与上文直接、清晰、准确作答，不寒暄、不编造、不重复；代码放入带语言标记的 Markdown 代码块。";
		}

		internal static bool NeedsCodeActionProtocol(bool hasAttachments, string userPrompt)
		{
			string p = (userPrompt ?? "").Trim();
			if (string.IsNullOrEmpty(p)) return false;
			bool asksDiskAction =
				p.IndexOf("生成文件", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("创建文件", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("保存为", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("保存到", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("写入文件", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("修改文件", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("帮我改", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("直接改", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("直接修复", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("运行验证", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("执行验证", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("跑一下", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("落盘", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("打补丁", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("code_action", StringComparison.OrdinalIgnoreCase) >= 0;
			if (asksDiskAction) return true;
			if (hasAttachments && (p.IndexOf("修复", StringComparison.Ordinal) >= 0 || p.IndexOf("修改", StringComparison.Ordinal) >= 0 || p.IndexOf("重构", StringComparison.Ordinal) >= 0))
			{
				return true;
			}
			return false;
		}

		public static string BuildTurnGuidance(bool hasAttachments, string userPrompt)
		{
			string p = (userPrompt ?? "").Trim();
			bool asksOnlyResult = p.IndexOf("只输出", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("仅输出", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只回复", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("仅回复", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("不要解释", StringComparison.Ordinal) >= 0;
			bool asksExplain = p.IndexOf("为什么", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("详细", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("逐项", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("步骤", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("过程", StringComparison.Ordinal) >= 0;
			UserIntent intent = ClassifyIntent(hasAttachments, userPrompt);
			switch (intent)
			{
			case UserIntent.StrictFormat:
				return "【输出要求】先在内部核对题意、运算顺序和数据结构，再只给出指定格式的最终结果。仅要求数字或选项字母时禁止输出算式、单位和说明。";
			case UserIntent.OfficeEditOrCreate:
				return OfficeAgentInstruction();
			case UserIntent.Quiz:
				if (asksOnlyResult && !asksExplain)
				{
					return "【答题要求】直接按用户要求的格式输出最终选项或结果，禁止添加多余解释。";
				}
				return "【答题要求】先简明分析各选项，最后单独一行给出“答案：”及正确选项字母。Python 条件按 bool(表达式) 判断。";
			case UserIntent.CodeFix:
				if (NeedsCodeActionProtocol(hasAttachments, userPrompt))
				{
					return "【排错要求】指出错误类型、出错行根因并给最小修复代码；如需直接落盘修改，末尾附加 <code_action>{\"action\":\"patch_file\",\"filename\":\"原文件名\",\"run\":true,\"edits\":[{\"search\":\"原行\",\"replace\":\"新行\"}]}</code_action>。";
				}
				return "【排错要求】简明指出错误类型、出错行根因，并给出最小侵入修复代码。";
			case UserIntent.CrawlerOrCoding:
				return CodingInstruction(hasAttachments, userPrompt);
			case UserIntent.DocSummary:
				return "【文档要求】严格依据附件内容分点总结、提炼或整理为 Markdown 表格，不编造数据。";
			default:
				return AgentToolbox.BuildDynamicToolInstruction(userPrompt, false) ?? "";
			}
		}

		/// <summary>
		/// 按任务类型选择单轮输出上限（纯 CPU 单答案短题收紧至 128 token 省算力，长文/代码/附件/工具/GPU 均保持完整预算）。
		/// </summary>
		internal static int SelectOutputLimit(int baseLimit, bool isCpu, bool hasAttachment, UserIntent intent, string prompt)
		{
			if (!isCpu || hasAttachment || baseLimit <= 128)
			{
				return baseLimit;
			}
			string p = (prompt ?? "").Trim();
			if (string.IsNullOrEmpty(p) || p.Length > 260)
			{
				return baseLimit;
			}
			if (intent == UserIntent.CrawlerOrCoding || intent == UserIntent.CodeFix || intent == UserIntent.OfficeEditOrCreate || intent == UserIntent.DocSummary)
			{
				return baseLimit;
			}
			// 凡是要求长文、详细解释、多题、代码、表格、继续输出的，绝不降预算
			string[] longKeywords = new string[]
			{
				"详细", "解释", "步骤", "过程", "举例", "代码", "脚本", "文章", "说明文", "作文", "总结", "报告",
				"表格", "列表", "继续", "全部", "依次列出", "1到", "多题", "逐题", "几道"
			};
			for (int i = 0; i < longKeywords.Length; i++)
			{
				if (p.IndexOf(longKeywords[i], StringComparison.Ordinal) >= 0)
				{
					return baseLimit;
				}
			}
			bool asksSingleShortOutput =
				p.IndexOf("只输出阿拉伯数字", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只输出数字", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只输出选项字母", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只输出字母", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只回复人名", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只回复四个字", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只输出一个", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只输出两个", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("仅输出数字", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("仅输出选项", StringComparison.Ordinal) >= 0;
			if (asksSingleShortOutput)
			{
				return Math.Min(baseLimit, 128);
			}
			return baseLimit;
		}

		public static string StrictFormatInstruction()
		{
			return "你是精确指令执行助手。用户要求只回复特定文字、固定字数、指定条数或特定格式时，必须一字不差地严格遵守，绝不添加额外解释、问候、标点或多余代码块。示例：用户说“只回复四个字：一切顺利”，你只输出“一切顺利”。";
		}

		public static string GeneralInstruction()
		{
			return FixedBaseSystemInstruction();
		}

		public static string AnswerInstruction()
		{
			return "你是离线答题与编程排错助手。如用户指定了输出格式或字数限制，必须优先严格遵守。面对选择题时，先逐项简洁分析每个选项的对错，最后单独一行给出“答案：”及正确选项字母（单选题只选一个，多选题列出全部正确选项）。Python 条件表达式按 bool(表达式) 判断。\n" +
				"需要修复代码报错时，必须遵循三步根因修复法：① 简明指出错误类型；② 指出精确出错行号与根因；③ 给出最小侵入修复代码（放进带语言标记的 Markdown 代码块）。不要输出寒暄；确实缺少条件时直接说明，不要编造。";
		}

		public static string CodingInstruction()
		{
			return CodingInstruction(false, "");
		}

		public static string CodingInstruction(bool hasAttachments, string userPrompt)
		{
			string p = userPrompt ?? "";
			bool isCrawler = p.IndexOf("爬虫", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("爬取", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("抓取", StringComparison.Ordinal) >= 0;
			StringBuilder sb = new StringBuilder();
			sb.Append("直接给出完整、可运行、结构清晰的代码并放入带语言标记的 Markdown 代码块，避免冗长寒暄与重复输出。");
			if (isCrawler)
			{
				sb.Append("编写爬虫时包含 User-Agent、timeout、异常处理、编码识别与请求间隔；若需动态渲染给出 Playwright/Selenium 方案。");
			}
			if (NeedsCodeActionProtocol(hasAttachments, p))
			{
				sb.Append("\n如需直接生成/修改本地文件并运行验证，仅在回复末尾附加一个合法 JSON：\n");
				sb.Append("1) 新建：<code_action>{\"action\":\"create_file\",\"filename\":\"demo.py\",\"run\":true,\"content\":\"print('ok')\"}</code_action>\n");
				sb.Append("2) 局部修改：<code_action>{\"action\":\"patch_file\",\"filename\":\"demo.py\",\"run\":true,\"edits\":[{\"search\":\"旧代码\",\"replace\":\"新代码\"}]}</code_action>");
			}
			return sb.ToString();
		}

		public static string DocSummaryInstruction()
		{
			return "你是离线文档与办公套件分析助手。严格基于用户提供的 Word、Excel、PPT、PDF 或截图内容进行总结、计算分析、表格整理、大纲提炼或翻译，条理清晰、分点呈现，不编造原文中不存在的数据。若用户要求整理成表格或报表，请输出标准 Markdown 表格；若要求制作 PPT 大纲，请用 `## 标题` 分页并列出简明要点；若文档中包含题目，则直接逐题解答。";
		}

		public static string OfficeAgentInstruction()
		{
			return "你是离线 Office 全家桶智能操作助手，可以直接生成或修改真实的 Word(.docx)、Excel(.xlsx)、PowerPoint(.pptx) 文件。\n" +
				"当用户要求新建或修改 Office 文件时，先简明说明操作内容，然后在回复末尾输出一个严格合法的 JSON 动作块（用 <office_action> 和 </office_action> 包裹，禁止注释和多余逗号）：\n" +
				"1) 新建 Word：<office_action>{\"action\":\"create_docx\",\"filename\":\"报告.docx\",\"title\":\"标题\",\"markdown\":\"## 小节\\n正文内容\"}</office_action>\n" +
				"2) 新建 Excel：<office_action>{\"action\":\"create_xlsx\",\"filename\":\"报表.xlsx\",\"sheet\":\"Sheet1\",\"rows\":[[\"项目\",\"金额\"],[\"A\",100],[\"合计\",\"=SUM(B2:B2)\"]]}</office_action>\n" +
				"3) 新建 PPT：<office_action>{\"action\":\"create_pptx\",\"filename\":\"汇报.pptx\",\"title\":\"总标题\",\"slides\":[{\"title\":\"第一页\",\"bullets\":[\"要点1\",\"要点2\"]}]}</office_action>\n" +
				"4) 修改已有 Word（依据附件中的 [P1]、[P2] 段落号）：<office_action>{\"action\":\"edit_docx\",\"edits\":[{\"paragraph\":2,\"mode\":\"replace\",\"text\":\"新内容\"}],\"append\":[\"末尾追加段落\"]}</office_action>（mode 可为 replace 或 insert_after）\n" +
				"5) 修改已有 Excel（依据附件中的行列坐标，如 D2）：<office_action>{\"action\":\"edit_xlsx\",\"cells\":[{\"sheet\":\"工作表名\",\"cell\":\"E1\",\"value\":\"总计\"},{\"sheet\":\"工作表名\",\"cell\":\"E2\",\"value\":\"=B2*C2\"}]}</office_action>\n" +
				"6) 修改已有 PPT（依据附件中的第几页与 [Box N]）：<office_action>{\"action\":\"edit_pptx\",\"edits\":[{\"slide\":1,\"box\":2,\"text\":\"新内容\"}],\"add_slides\":[{\"title\":\"新增页\",\"bullets\":[\"要点1\"]}]}</office_action>";
		}

		public static string SelectSystemInstruction(bool hasAttachments, string userPrompt)
		{
			switch (ClassifyIntent(hasAttachments, userPrompt))
			{
			case UserIntent.StrictFormat:
				return StrictFormatInstruction();
			case UserIntent.OfficeEditOrCreate:
				return OfficeAgentInstruction();
			case UserIntent.Quiz:
				return AnswerInstruction();
			case UserIntent.CodeFix:
				return AnswerInstruction();
			case UserIntent.CrawlerOrCoding:
				return CodingInstruction(hasAttachments, userPrompt);
			case UserIntent.DocSummary:
				return DocSummaryInstruction();
			default:
				{
					string baseInstr = GeneralInstruction();
					string dynamicTools = AgentToolbox.BuildDynamicToolInstruction(userPrompt, false);
					return string.IsNullOrEmpty(dynamicTools) ? baseInstr : (baseInstr + "\n" + dynamicTools);
				}
			}
		}

		public static void CheckContextLength(string prompt)
		{
			if (prompt.Length > MaxContextCharacters)
			{
				throw new InvalidOperationException("本次内容约 " + prompt.Length + " 字符，超过 " + MaxContextCharacters + " 字符上限。请减少附件或只保留相关代码，避免模型漏读。");
			}
		}

		public static string KeepRecent(string prompt, string recent, int maxCharacters)
		{
			int length = recent.Length;
			while (length > 0 && length + prompt.Length + 100 > maxCharacters)
			{
				int num = recent.IndexOf("【对话】", Math.Max(1, length / 4), StringComparison.Ordinal);
				if (num < 0)
				{
					break;
				}
				recent = recent.Substring(num);
				length = recent.Length;
			}
			return recent;
		}

		public static string BuildHistory(IEnumerable<StoredMessage> messages, string prompt, int maxCharacters)
		{
			StringBuilder stringBuilder = new StringBuilder();
			foreach (StoredMessage message in messages)
			{
				string value = message.Content + (string.IsNullOrWhiteSpace(message.Attachment) ? "" : ("\r\n" + message.Attachment));
				stringBuilder.Append("【对话】").Append(message.Role).Append("：")
					.Append(value)
					.Append("\r\n");
				while (stringBuilder.Length > 0 && stringBuilder.Length + prompt.Length + 100 > maxCharacters)
				{
					stringBuilder.Remove(0, Math.Min(500, stringBuilder.Length));
				}
			}
			return stringBuilder.ToString();
		}

		/// <summary>
		/// 判断是否为高度依赖上一轮对话的短追问（如“告诉我报错原因”“为什么报错”），避免无关知识库 RAG 抢占历史预算。
		/// </summary>
		internal static bool IsShortContextualFollowUp(string userPrompt)
		{
			string p = (userPrompt ?? "").Trim();
			if (string.IsNullOrEmpty(p) || p.Length > 48)
			{
				return false;
			}
			string[] cues = new string[]
			{
				"报错原因", "错误原因", "为什么报错", "为什么错", "哪里错", "错在哪", "啥原因", "什么原因",
				"原因是什么", "解释一下", "说明一下", "详细说说", "怎么改", "怎么修", "为啥", "继续", "上一", "刚才", "这个错"
			};
			for (int i = 0; i < cues.Length; i++)
			{
				if (p.IndexOf(cues[i], StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return true;
				}
			}
			return false;
		}

		private static string CompactHistoryMessage(string content, int maxChars)
		{
			if (string.IsNullOrEmpty(content) || maxChars <= 0)
			{
				return "";
			}
			if (content.Length <= maxChars)
			{
				return content;
			}
			if (maxChars < 60)
			{
				return content.Substring(0, maxChars);
			}
			string marker = "\r\n...(历史较长已压缩)...\r\n";
			int body = Math.Max(24, maxChars - marker.Length);
			// 保留前 45%（问题/代码开头）+ 后 55%（末尾报错摘要/关键结论）
			int headLen = Math.Max(12, (int)(body * 0.45));
			int tailLen = Math.Max(12, body - headLen);
			return content.Substring(0, headLen).TrimEnd() + marker + content.Substring(content.Length - tailLen).TrimStart();
		}

		/// <summary>
		/// 构造标准多轮 OpenAI messages 数组，最大化 llama-server KV Cache 前缀复用率。
		/// 当预算紧张（如纯 CPU 3072 字符）时，优先压缩保留最近一轮 user+assistant 上下文，绝不因单条超长而整段丢弃导致“失忆”。
		/// </summary>
		public static List<Dictionary<string, object>> BuildMessages(IEnumerable<StoredMessage> history, string currentPrompt, int maxCharacters, string systemPrompt)
		{
			List<Dictionary<string, object>> result = new List<Dictionary<string, object>>();
			result.Add(new Dictionary<string, object>
			{
				{ "role", "system" },
				{ "content", systemPrompt }
			});

			int remaining = maxCharacters - (currentPrompt != null ? currentPrompt.Length : 0) - (systemPrompt != null ? systemPrompt.Length : 0) - 100;
			if (history != null && remaining > 0)
			{
				List<StoredMessage> list = new List<StoredMessage>(history);
				List<Dictionary<string, object>> kept = new List<Dictionary<string, object>>();
				for (int i = list.Count - 1; i >= 0; i--)
				{
					StoredMessage msg = list[i];
					if (msg == null)
					{
						continue;
					}
					string role = string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
					string content = (msg.Content ?? "") + (string.IsNullOrWhiteSpace(msg.Attachment) ? "" : ("\r\n" + msg.Attachment));
					if (string.IsNullOrWhiteSpace(content))
					{
						continue;
					}

					// 为最近一对 (user + assistant) 保底：如果当前是最新一条 assistant 且前面还有消息，最多占一半剩余空间，把另一半留给紧邻的上一条 user
					int effectiveCap = remaining - 20;
					if (kept.Count == 0 && role == "assistant" && i > 0 && remaining >= 320 && content.Length + 20 > remaining / 2)
					{
						effectiveCap = Math.Max(140, (remaining / 2) - 20);
					}

					if (content.Length <= effectiveCap)
					{
						remaining -= (content.Length + 20);
						kept.Add(new Dictionary<string, object>
						{
							{ "role", role },
							{ "content", content }
						});
					}
					else if (kept.Count < 2 && effectiveCap >= 120)
					{
						string compacted = CompactHistoryMessage(content, effectiveCap);
						remaining -= (compacted.Length + 20);
						kept.Add(new Dictionary<string, object>
						{
							{ "role", role },
							{ "content", compacted }
						});
					}
					else
					{
						break;
					}
				}
				kept.Reverse();
				while (kept.Count > 0 && string.Equals(kept[0]["role"] as string, "assistant", StringComparison.OrdinalIgnoreCase))
				{
					kept.RemoveAt(0);
				}
				result.AddRange(kept);
			}

			result.Add(new Dictionary<string, object>
			{
				{ "role", "user" },
				{ "content", currentPrompt ?? "" }
			});
			return result;
		}

		internal static int EffectiveMaxTokens(int contextSize, int configuredMax, bool isCpu)
		{
			int safeCtx = Math.Max(2048, contextSize);
			int cfg = (configuredMax <= 0) ? 2048 : configuredMax;
			int cpuCap = isCpu ? Math.Min(cfg, 2560) : cfg;
			return Math.Max(256, Math.Min(cpuCap, Math.Max(512, safeCtx / 2)));
		}

		public static int RequestCharacterBudget(int contextSize, int maxTokens)
		{
			int safeCtx = Math.Max(2048, contextSize);
			int safeMaxOut = Math.Min(Math.Max(256, maxTokens), Math.Max(512, safeCtx / 2));
			int num = safeCtx - safeMaxOut - 512;
			if (num < 512)
			{
				num = 512;
			}
			return Math.Min(MaxContextCharacters, num);
		}
	}
}
