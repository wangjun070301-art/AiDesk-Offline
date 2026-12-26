using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AiDesk
{
	/// <summary>
	/// 确定性本地直答引擎（v4.1 重构独立模块）：
	/// 仅在题意完整、无歧义、无附件且存在确定性算法时直接求值；
	/// 任何模糊条件、上下文指代、未实现语法或潜在错误一律返回 null 回退模型，宁可漏命中也绝不误命中。
	/// </summary>
	internal static class LocalFastPathEngine
	{
		private const int MaxInputChars = 140;
		private const int MaxNestingDepth = 16;

		public static string TryResolve(string appRoot, string userPrompt, bool hasAttachments)
		{
			if (hasAttachments || string.IsNullOrWhiteSpace(userPrompt) || userPrompt.Length > MaxInputChars)
			{
				return null;
			}
			string p = userPrompt.Trim();
			bool strictOnly = IsStrictResultOnly(p);
			Stopwatch sw = Stopwatch.StartNew();

			// 1. 直接时间 / 星期查询
			if (Regex.IsMatch(p, @"^(?:现在几点|当前时间|今天几号|今天星期几|今天是星期几|几点了)[？\?！!。]*$"))
			{
				ToolExecutionResult r = AgentToolbox.ExecuteDateTimeFast();
				sw.Stop();
				return strictOnly ? r.Output : string.Format("**本地处理 · {0} ms**\r\n\r\n{1}", sw.ElapsedMilliseconds, r.Output);
			}

			// 2. 直接系统体检 / 待办查看
			if (Regex.IsMatch(p, @"^(?:系统体检|本机体检|查看本机配置|查看电脑配置|查看磁盘空间|查本机ip)[？\?！!。]*$", RegexOptions.IgnoreCase))
			{
				ToolExecutionResult r = AgentToolbox.ExecuteSystemInfoFast();
				sw.Stop();
				return strictOnly ? r.Output : string.Format("**本地处理 · {0} ms**\r\n\r\n```\r\n{1}\r\n```", sw.ElapsedMilliseconds, r.Output);
			}
			if (Regex.IsMatch(p, @"^(?:查看待办|待办清单|我的待办|列出待办)[？\?！!。]*$"))
			{
				ToolExecutionResult r = AgentToolbox.ExecuteTodoListFast(appRoot);
				sw.Stop();
				return strictOnly ? r.Output : string.Format("**本地处理 · {0} ms**\r\n\r\n{1}", sw.ElapsedMilliseconds, r.Output);
			}

			// 若包含明显上下文指代或模糊数量词，绝不猜测，直接交给模型
			if (ContainsAmbiguousReference(p))
			{
				return null;
			}

			// 3. 纯 Excel 公式生成（仅当明确要公式、非要实际数据且无歧义时）
			string excelFormula = TryResolveExcelFormula(p);
			if (!string.IsNullOrEmpty(excelFormula))
			{
				sw.Stop();
				return strictOnly ? excelFormula : string.Format("**本地处理 · {0} ms**\r\n\r\n`{1}`", sw.ElapsedMilliseconds, excelFormula);
			}

			// 4. 受限 Python 字面量 len / 索引 / 切片确定性求值
			string pyResult = TryResolveSafePythonLiteral(p);
			if (!string.IsNullOrEmpty(pyResult))
			{
				sw.Stop();
				return strictOnly ? pyResult : string.Format("**本地处理 · {0} ms**\r\n\r\n`{1}`", sw.ElapsedMilliseconds, pyResult);
			}

			// 5. 分步折扣 / 涨跌百分比（高精度 decimal 运算）
			string pctResult = TryResolveChainedPercentage(p);
			if (!string.IsNullOrEmpty(pctResult))
			{
				sw.Stop();
				return strictOnly ? pctResult : string.Format("**本地处理 · {0} ms**\r\n\r\n**`{1}`**", sw.ElapsedMilliseconds, pctResult);
			}

			// 6. 单位或进制直接换算（支持全角/严格输出）
			string convResult = TryResolveUnitOrBaseConvert(p, strictOnly);
			if (!string.IsNullOrEmpty(convResult))
			{
				sw.Stop();
				return strictOnly ? convResult : string.Format("**本地处理 · {0} ms**\r\n\r\n`{1}`", sw.ElapsedMilliseconds, convResult);
			}

			// 7. 纯数学表达式（支持全角 × ÷，严格保留 % 为取余运算）
			string mathDisplay;
			string mathValue = TryResolveMathExpression(p, out mathDisplay);
			if (!string.IsNullOrEmpty(mathValue))
			{
				sw.Stop();
				return strictOnly ? mathValue : string.Format("**本地处理 · {0} ms**\r\n\r\n`{1}` = **`{2}`**", sw.ElapsedMilliseconds, mathDisplay, mathValue);
			}

			return null;
		}

		internal static bool IsStrictResultOnly(string p)
		{
			if (string.IsNullOrEmpty(p)) return false;
			return p.IndexOf("只输出", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("仅输出", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只回复", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("仅回复", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("不要解释", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("无需解释", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只要结果", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("只给结果", StringComparison.Ordinal) >= 0;
		}

		private static bool ContainsAmbiguousReference(string p)
		{
			string[] markers = new string[]
			{
				"一些", "若干", "大约", "大概", "左右", "上一轮", "上一次", "上面", "刚才",
				"这个文件", "那个文件", "实际数值", "实际值", "帮我改", "修改文件", "写入", "保存"
			};
			for (int i = 0; i < markers.Length; i++)
			{
				if (p.IndexOf(markers[i], StringComparison.Ordinal) >= 0)
				{
					return true;
				}
			}
			return false;
		}

		private static string StripFormatDirectives(string p)
		{
			string s = p ?? "";
			s = Regex.Replace(s, @"[，,。；;\s]*(?:只输出|仅输出|只回复|仅回复|不要解释|无需解释|只要结果|只给结果)[^。！？\?!]*[。！？\?!]*$", "");
			return s.Trim();
		}

		private static string TryResolveExcelFormula(string p)
		{
			if (p.IndexOf("公式", StringComparison.Ordinal) < 0)
			{
				return null;
			}
			// 含否定、修正或条件表达时保守交回模型，防止误吞“不要求和，求平均”类句式
			if (p.IndexOf("不要", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("无需", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("不用", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("别", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("排除", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("改为", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("而不是", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("条件", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("大于", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("小于", StringComparison.Ordinal) >= 0 ||
				p.IndexOf("如果", StringComparison.Ordinal) >= 0)
			{
				return null;
			}
			bool mentionsExcel = p.IndexOf("excel", StringComparison.OrdinalIgnoreCase) >= 0 ||
				p.IndexOf("单元格", StringComparison.Ordinal) >= 0 ||
				Regex.IsMatch(p, @"\b[A-Za-z]{1,2}\d{1,5}\s*(?:到|至|:|-)\s*[A-Za-z]{1,2}\d{1,5}\b");
			if (!mentionsExcel)
			{
				return null;
			}
			MatchCollection rangeMatches = Regex.Matches(p, @"\b([A-Za-z]{1,2}\d{1,5})\s*(?:到|至|:|-)\s*([A-Za-z]{1,2}\d{1,5})\b");
			// 仅当有且只有一个明确区域时直答，多区域一律交回模型
			if (rangeMatches.Count != 1)
			{
				return null;
			}
			Match rangeMatch = rangeMatches[0];
			string startCell = rangeMatch.Groups[1].Value.ToUpperInvariant();
			string endCell = rangeMatch.Groups[2].Value.ToUpperInvariant();

			List<string> matchedFns = new List<string>();
			if (p.IndexOf("求和", StringComparison.Ordinal) >= 0 || p.IndexOf("总和", StringComparison.Ordinal) >= 0 || p.IndexOf("合计", StringComparison.Ordinal) >= 0)
			{
				matchedFns.Add("SUM");
			}
			if (p.IndexOf("平均", StringComparison.Ordinal) >= 0 || p.IndexOf("均值", StringComparison.Ordinal) >= 0)
			{
				matchedFns.Add("AVERAGE");
			}
			if (p.IndexOf("最大", StringComparison.Ordinal) >= 0)
			{
				matchedFns.Add("MAX");
			}
			if (p.IndexOf("最小", StringComparison.Ordinal) >= 0)
			{
				matchedFns.Add("MIN");
			}
			if (p.IndexOf("计数", StringComparison.Ordinal) >= 0 || p.IndexOf("个数", StringComparison.Ordinal) >= 0)
			{
				matchedFns.Add("COUNT");
			}
			// 仅当明确命中单一聚合操作时直答，多个不同操作一律交回模型
			if (matchedFns.Count != 1)
			{
				return null;
			}
			return "=" + matchedFns[0] + "(" + startCell + ":" + endCell + ")";
		}

		private static bool TryGetMoneyScale(string unit, out decimal factor)
		{
			string u = (unit ?? "").Trim();
			if (u == "" || u == "元" || u == "块")
			{
				factor = 1m;
				return true;
			}
			if (u == "千" || u == "千元")
			{
				factor = 1000m;
				return true;
			}
			if (u == "万" || u == "万元")
			{
				factor = 10000m;
				return true;
			}
			factor = 1m;
			return false;
		}

		private static bool TryExtractTargetMoneyScale(string fullPrompt, out decimal targetFactor)
		{
			targetFactor = 1m;
			if (string.IsNullOrEmpty(fullPrompt)) return false;
			Match m = Regex.Match(fullPrompt, @"(?:以|按|用|换算为|转为|只输出|仅输出)\s*(万元|千元|万|千|元|块)(?:为单位|数值|数字|金额)?");
			if (!m.Success) return false;
			return TryGetMoneyScale(m.Groups[1].Value, out targetFactor);
		}

		private static string TryResolveChainedPercentage(string p)
		{
			// 在剥离格式指令前先读取原始目标单位约束（如“以元为单位”“只输出万元数值”）
			decimal targetScale;
			bool hasTargetScale = TryExtractTargetMoneyScale(p, out targetScale);

			string core = StripFormatDirectives(p);
			// 必须出现明确的初始基准数（按最长单位优先匹配：万元/千元/万/千/元/块）
			Regex baseRx = new Regex(@"(?:原价|原来|初始(?:价|值)?|本金|售价|价格|定价)\s*(?:为|是)?\s*(\d+(?:\.\d+)?)\s*(万元|千元|万|千|元|块)?");
			MatchCollection baseMatches = baseRx.Matches(core);
			Match baseMatch = null;
			if (baseMatches.Count == 1)
			{
				baseMatch = baseMatches[0];
			}
			else if (baseMatches.Count > 1)
			{
				// 多个基准价交给模型，绝不猜测
				return null;
			}
			else
			{
				Match headMatch = Regex.Match(core, @"^(\d+(?:\.\d+)?)\s*(万元|千元|万|千|元|块)\s*[，,]");
				if (headMatch.Success) baseMatch = headMatch;
			}
			if (baseMatch == null || !baseMatch.Success)
			{
				return null;
			}
			decimal value;
			if (!decimal.TryParse(baseMatch.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out value))
			{
				return null;
			}
			decimal sourceScale;
			if (!TryGetMoneyScale(baseMatch.Groups[2].Value, out sourceScale))
			{
				return null;
			}
			value = value * sourceScale;

			// 按文本中出现的先后顺序收集所有百分比变化步骤
			Regex stepRx = new Regex(
				@"(?<discount>打\s*(?<dnum>\d+(?:\.\d+)?|[一二三四五六七八九][一二三四五六七八九半]?)\s*折)" +
				@"|(?<up>(?:再|又|后|先)?(?:涨价|上涨|涨了?|提高|增加|加价|上浮)\s*(?<unum>\d+(?:\.\d+)?)\s*%)" +
				@"|(?<down>(?:再|又|后|先)?(?:降价|下降|降了?|减少|减价|下调|降低|便宜)\s*(?<nnum>\d+(?:\.\d+)?)\s*%)",
				RegexOptions.Compiled);

			MatchCollection steps = stepRx.Matches(core);
			if (steps.Count == 0)
			{
				return null;
			}
			// 若文本中还存在“满减”“加 N 元”“减 N 元”等混合绝对金额变化，交给模型避免算错
			if (Regex.IsMatch(core, @"满\s*\d+|(?:再|又)?(?:加|减|优惠|立减|便宜)\s*\d+(?:\.\d+)?\s*(?:万元|千元|万|千|元|块)"))
			{
				return null;
			}

			foreach (Match m in steps)
			{
				if (m.Groups["discount"].Success)
				{
					decimal rate;
					if (!TryParseChineseDiscount(m.Groups["dnum"].Value, out rate))
					{
						return null;
					}
					value = value * rate;
				}
				else if (m.Groups["up"].Success)
				{
					decimal pct;
					if (!decimal.TryParse(m.Groups["unum"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out pct))
					{
						return null;
					}
					value = value * (1m + pct / 100m);
				}
				else if (m.Groups["down"].Success)
				{
					decimal pct;
					if (!decimal.TryParse(m.Groups["nnum"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out pct))
					{
						return null;
					}
					value = value * (1m - pct / 100m);
				}
			}

			decimal outputScale = hasTargetScale ? targetScale : sourceScale;
			if (outputScale > 0m)
			{
				value = value / outputScale;
			}
			return FormatDecimalClean(value);
		}

		private static bool TryParseChineseDiscount(string raw, out decimal rate)
		{
			rate = 0m;
			if (string.IsNullOrWhiteSpace(raw)) return false;
			string s = raw.Trim();
			decimal num;
			if (decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out num))
			{
				if (num <= 0m || num >= 100m) return false;
				rate = (num >= 10m) ? (num / 100m) : (num / 10m);
				return true;
			}
			if (s.Length == 1)
			{
				int d = ChineseDigit(s[0]);
				if (d <= 0) return false;
				rate = d / 10m;
				return true;
			}
			if (s.Length == 2)
			{
				int d1 = ChineseDigit(s[0]);
				if (d1 <= 0) return false;
				if (s[1] == '半')
				{
					rate = (d1 + 0.5m) / 10m;
					return true;
				}
				int d2 = ChineseDigit(s[1]);
				if (d2 < 0) return false;
				rate = (d1 * 10 + d2) / 100m;
				return true;
			}
			return false;
		}

		private static int ChineseDigit(char c)
		{
			switch (c)
			{
				case '一': return 1;
				case '二': return 2;
				case '三': return 3;
				case '四': return 4;
				case '五': return 5;
				case '六': return 6;
				case '七': return 7;
				case '八': return 8;
				case '九': return 9;
				case '零': return 0;
				default: return -1;
			}
		}

		private static string FormatDecimalClean(decimal value)
		{
			decimal rounded = Math.Round(value, 10, MidpointRounding.AwayFromZero);
			if (rounded == decimal.Truncate(rounded))
			{
				return decimal.Truncate(rounded).ToString("0", CultureInfo.InvariantCulture);
			}
			return rounded.ToString("0.##########", CultureInfo.InvariantCulture);
		}

		private static string TryResolveUnitOrBaseConvert(string p, bool strictOnly)
		{
			string core = StripFormatDirectives(p);
			Match um = Regex.Match(
				core,
				@"^(?:把)?\s*([0-9A-Fa-f\.\-]+)\s*(mm|cm|m|km|inch|in|ft|mile|mg|g|kg|t|lb|oz|b|kb|mb|gb|tb|c|f|k|dec|hex|bin|oct|十进制|十六进制|二进制|八进制)?\s*(?:转成?|换算成?|等于多少|to)\s*(mm|cm|m|km|inch|in|ft|mile|mg|g|kg|t|lb|oz|b|kb|mb|gb|tb|c|f|k|dec|hex|bin|oct|十进制|十六进制|二进制|八进制)[？\?！!。]*$",
				RegexOptions.IgnoreCase);
			if (!um.Success) return null;

			string val = um.Groups[1].Value;
			string fromU = NormalizeUnitAlias(um.Groups[2].Value);
			string toU = NormalizeUnitAlias(um.Groups[3].Value);
			if (string.IsNullOrEmpty(fromU) && (toU == "hex" || toU == "bin" || toU == "oct")) fromU = "dec";
			if (string.IsNullOrEmpty(fromU) || string.IsNullOrEmpty(toU)) return null;

			try
			{
				ToolExecutionResult r = AgentToolbox.ExecuteUnitConvertFast(val, fromU, toU);
				if (r == null || !r.Success || string.IsNullOrWhiteSpace(r.Output)) return null;
				if (strictOnly)
				{
					// 提取 "255 (dec) = FF (hex)" 中的纯净目标值 "FF"
					int eq = r.Output.IndexOf('=');
					if (eq >= 0)
					{
						string rhs = r.Output.Substring(eq + 1).Trim();
						int paren = rhs.IndexOf('(');
						if (paren > 0) rhs = rhs.Substring(0, paren).Trim();
						if (p.IndexOf("小写", StringComparison.Ordinal) >= 0) rhs = rhs.ToLowerInvariant();
						return rhs;
					}
				}
				return r.Output;
			}
			catch
			{
				return null;
			}
		}

		private static string NormalizeUnitAlias(string u)
		{
			string s = (u ?? "").Trim().ToLowerInvariant();
			if (s == "十进制") return "dec";
			if (s == "十六进制") return "hex";
			if (s == "二进制") return "bin";
			if (s == "八进制") return "oct";
			return s;
		}

		private static string TryResolveMathExpression(string p, out string normalizedDisplay)
		{
			normalizedDisplay = null;
			string core = StripFormatDirectives(p);
			string mathCandidate = Regex.Replace(core, @"^(?:请|帮我)?(?:计算|算一下|求值|算下)\s*", "");
			mathCandidate = Regex.Replace(mathCandidate, @"\s*(?:等于多少|是多少|=|＝|\?|？|。)+$", "").Trim();
			// 规范化常见全角运算符
			string normalized = mathCandidate
				.Replace('×', '*').Replace('✕', '*').Replace('✖', '*')
				.Replace('÷', '/')
				.Replace('＋', '+').Replace('－', '-')
				.Replace('（', '(').Replace('）', ')');
			if (normalized.Length < 3) return null;
			if (!Regex.IsMatch(normalized, @"^[0-9\.\+\-\*/\^%\(\)\s,a-zA-Z]+$")) return null;
			if (!Regex.IsMatch(normalized, @"[\+\-\*/\^%]|sqrt|sin|cos|tan|log|ln|pow|abs", RegexOptions.IgnoreCase)) return null;
			try
			{
				double val = AgentToolbox.EvaluateSafeMath(normalized);
				if (double.IsNaN(val) || double.IsInfinity(val)) return null;
				normalizedDisplay = normalized;
				return Math.Abs(val - Math.Round(val)) < 1e-11
					? Math.Round(val).ToString("0", CultureInfo.InvariantCulture)
					: val.ToString("G15", CultureInfo.InvariantCulture);
			}
			catch
			{
				return null;
			}
		}

		// =========================================================================
		// 受限 Python 字面量安全求值器（仅支持字面量 + len / 索引 / 切片，零进程执行）
		// =========================================================================

		private static string TryResolveSafePythonLiteral(string p)
		{
			string core = StripFormatDirectives(p);
			// 匹配 len(...) 表达式
			Match lenMatch = Regex.Match(core, @"\blen\s*\((.+)\)", RegexOptions.Singleline);
			if (lenMatch.Success)
			{
				// 找到与 len( 匹配的闭合括号
				int openIdx = core.IndexOf('(', lenMatch.Index);
				int closeIdx = FindMatchingBracket(core, openIdx, '(', ')');
				if (closeIdx > openIdx)
				{
					string after = core.Substring(closeIdx + 1).Trim();
					// 若后面跟着其他运算或代码语句（例如 + 1 或 print），回退模型避免半截求值
					if (string.IsNullOrEmpty(after) || Regex.IsMatch(after, @"^(?:等于多少|的值是多少|是多少|结果是多少|的结果|=|＝|\?|？|。)*$"))
					{
						string inner = core.Substring(openIdx + 1, closeIdx - openIdx - 1).Trim();
						PyVal val;
						if (TryParsePyLiteral(inner, out val))
						{
							int len;
							if (TryGetPyLength(val, out len))
							{
								return len.ToString(CultureInfo.InvariantCulture);
							}
						}
					}
				}
				return null;
			}

			// 匹配纯容器/字符串字面量的索引或切片：例如 [0,1,2,3,4][1:4:2] 或 "abcdef"[::-1]
			string expr = Regex.Replace(core, @"^(?:Python\s*(?:中|的)?\s*)?(?:请问|求|计算)?\s*", "", RegexOptions.IgnoreCase);
			expr = Regex.Replace(expr, @"\s*(?:的结果是什么|等于什么|等于多少|是多少|=|＝|\?|？|。)+$", "").Trim();
			if (expr.Length >= 4 && (expr[0] == '[' || expr[0] == '(' || expr[0] == '\'' || expr[0] == '"'))
			{
				string sliceRes;
				if (TryEvalLiteralSubscriptOrSlice(expr, out sliceRes))
				{
					return sliceRes;
				}
			}
			return null;
		}

		private static int FindMatchingBracket(string s, int openIdx, char openCh, char closeCh)
		{
			int depth = 0;
			bool inStr = false;
			char quote = '\0';
			for (int i = openIdx; i < s.Length; i++)
			{
				char c = s[i];
				if (inStr)
				{
					if (c == '\\' && i + 1 < s.Length) { i++; continue; }
					if (c == quote) inStr = false;
					continue;
				}
				if (c == '\'' || c == '"')
				{
					inStr = true;
					quote = c;
					continue;
				}
				if (c == openCh) depth++;
				else if (c == closeCh)
				{
					depth--;
					if (depth == 0) return i;
				}
			}
			return -1;
		}

		private enum PyKind { Int, Float, Str, Bool, None, List, Tuple, Set, Dict }

		private sealed class PyVal
		{
			public PyKind Kind;
			public long IntVal;
			public double FloatVal;
			public string StrVal;
			public bool BoolVal;
			public List<PyVal> Items;
			public List<KeyValuePair<PyVal, PyVal>> DictItems;

			public string ToPythonRepr()
			{
				switch (Kind)
				{
					case PyKind.Int: return IntVal.ToString(CultureInfo.InvariantCulture);
					case PyKind.Float: return FloatVal.ToString("G15", CultureInfo.InvariantCulture);
					case PyKind.Bool: return BoolVal ? "True" : "False";
					case PyKind.None: return "None";
					case PyKind.Str: return "'" + (StrVal ?? "").Replace("\\", "\\\\").Replace("'", "\\'") + "'";
					case PyKind.List:
						return "[" + JoinItems(Items) + "]";
					case PyKind.Tuple:
						if (Items.Count == 1) return "(" + Items[0].ToPythonRepr() + ",)";
						return "(" + JoinItems(Items) + ")";
					default:
						return "";
				}
			}

			private static string JoinItems(List<PyVal> items)
			{
				StringBuilder sb = new StringBuilder();
				for (int i = 0; i < items.Count; i++)
				{
					if (i > 0) sb.Append(", ");
					sb.Append(items[i].ToPythonRepr());
				}
				return sb.ToString();
			}
		}

		private static bool TryGetPyLength(PyVal val, out int len)
		{
			len = 0;
			if (val == null) return false;
			switch (val.Kind)
			{
				case PyKind.Str:
					len = (val.StrVal != null) ? val.StrVal.Length : 0;
					return true;
				case PyKind.List:
				case PyKind.Tuple:
				case PyKind.Set:
					len = (val.Items != null) ? val.Items.Count : 0;
					return true;
				case PyKind.Dict:
					len = (val.DictItems != null) ? val.DictItems.Count : 0;
					return true;
				default:
					return false;
			}
		}

		private static bool TryEvalLiteralSubscriptOrSlice(string expr, out string result)
		{
			result = null;
			PyLiteralParser parser = new PyLiteralParser(expr);
			PyVal target;
			if (!parser.ParseValue(0, out target)) return false;
			parser.SkipWs();
			if (parser.Pos >= expr.Length || expr[parser.Pos] != '[') return false;
			int closeIdx = FindMatchingBracket(expr, parser.Pos, '[', ']');
			if (closeIdx <= parser.Pos || closeIdx != expr.Length - 1) return false;

			string sub = expr.Substring(parser.Pos + 1, closeIdx - parser.Pos - 1).Trim();
			if (string.IsNullOrEmpty(sub)) return false;

			if (target.Kind != PyKind.List && target.Kind != PyKind.Tuple && target.Kind != PyKind.Str)
			{
				return false;
			}

			int n = (target.Kind == PyKind.Str) ? target.StrVal.Length : target.Items.Count;

			if (sub.IndexOf(':') < 0)
			{
				int idx;
				if (!int.TryParse(sub, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx)) return false;
				if (idx < 0) idx += n;
				if (idx < 0 || idx >= n) return false;
				if (target.Kind == PyKind.Str)
				{
					result = "'" + target.StrVal[idx] + "'";
					return true;
				}
				result = target.Items[idx].ToPythonRepr();
				return true;
			}

			string[] parts = sub.Split(':');
			if (parts.Length < 2 || parts.Length > 3) return false;
			int? startOpt, stopOpt, stepOpt;
			if (!TryParseOptionalInt(parts[0], out startOpt) ||
				!TryParseOptionalInt(parts[1], out stopOpt) ||
				!TryParseOptionalInt(parts.Length == 3 ? parts[2] : "", out stepOpt))
			{
				return false;
			}
			int step = stepOpt.HasValue ? stepOpt.Value : 1;
			if (step == 0) return false;

			int start;
			int stop;
			if (step > 0)
			{
				start = startOpt.HasValue ? startOpt.Value : 0;
				stop = stopOpt.HasValue ? stopOpt.Value : n;
				if (start < 0) start += n;
				if (stop < 0) stop += n;
				if (start < 0) start = 0;
				if (start > n) start = n;
				if (stop < 0) stop = 0;
				if (stop > n) stop = n;
			}
			else
			{
				start = startOpt.HasValue ? startOpt.Value : (n - 1);
				stop = stopOpt.HasValue ? stopOpt.Value : -1;
				if (start < 0) start += n;
				if (stopOpt.HasValue && stop < 0) stop += n;
				if (start < -1) start = -1;
				if (start >= n) start = n - 1;
				if (stop < -1) stop = -1;
				if (stop >= n) stop = n - 1;
			}

			if (target.Kind == PyKind.Str)
			{
				StringBuilder sb = new StringBuilder();
				for (int i = start; step > 0 ? (i < stop) : (i > stop); i += step)
				{
					sb.Append(target.StrVal[i]);
				}
				result = "'" + sb.ToString() + "'";
				return true;
			}

			List<PyVal> sliced = new List<PyVal>();
			for (int i = start; step > 0 ? (i < stop) : (i > stop); i += step)
			{
				sliced.Add(target.Items[i]);
			}
			PyVal outVal = new PyVal { Kind = target.Kind, Items = sliced };
			result = outVal.ToPythonRepr();
			return true;
		}

		private static bool TryParseOptionalInt(string s, out int? value)
		{
			value = null;
			string t = (s ?? "").Trim();
			if (t.Length == 0) return true;
			int parsed;
			if (!int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)) return false;
			value = parsed;
			return true;
		}

		private static bool TryParsePyLiteral(string text, out PyVal val)
		{
			val = null;
			if (string.IsNullOrWhiteSpace(text)) return false;
			PyLiteralParser parser = new PyLiteralParser(text);
			if (!parser.ParseValue(0, out val)) return false;
			parser.SkipWs();
			return parser.Pos == text.Length;
		}

		private sealed class PyLiteralParser
		{
			private readonly string s;
			public int Pos;

			public PyLiteralParser(string input)
			{
				s = input ?? "";
				Pos = 0;
			}

			public void SkipWs()
			{
				while (Pos < s.Length && char.IsWhiteSpace(s[Pos])) Pos++;
			}

			public bool ParseValue(int depth, out PyVal val)
			{
				val = null;
				if (depth > MaxNestingDepth) return false;
				SkipWs();
				if (Pos >= s.Length) return false;
				char c = s[Pos];
				if (c == '[') return ParseSequence(depth + 1, '[', ']', PyKind.List, out val);
				if (c == '(') return ParseSequence(depth + 1, '(', ')', PyKind.Tuple, out val);
				if (c == '{') return ParseBraceContainer(depth + 1, out val);
				if (c == '\'' || c == '"') return ParseString(out val);
				if (c == '-' || c == '+' || char.IsDigit(c)) return ParseNumber(out val);
				if (MatchKeyword("True")) { val = new PyVal { Kind = PyKind.Bool, BoolVal = true }; return true; }
				if (MatchKeyword("False")) { val = new PyVal { Kind = PyKind.Bool, BoolVal = false }; return true; }
				if (MatchKeyword("None")) { val = new PyVal { Kind = PyKind.None }; return true; }
				return false;
			}

			private bool MatchKeyword(string kw)
			{
				if (Pos + kw.Length > s.Length) return false;
				if (string.CompareOrdinal(s, Pos, kw, 0, kw.Length) != 0) return false;
				if (Pos + kw.Length < s.Length && (char.IsLetterOrDigit(s[Pos + kw.Length]) || s[Pos + kw.Length] == '_')) return false;
				Pos += kw.Length;
				return true;
			}

			private bool ParseString(out PyVal val)
			{
				val = null;
				char quote = s[Pos++];
				StringBuilder sb = new StringBuilder();
				while (Pos < s.Length)
				{
					char c = s[Pos++];
					if (c == '\\')
					{
						if (Pos >= s.Length) return false;
						char esc = s[Pos++];
						switch (esc)
						{
							case 'n': sb.Append('\n'); break;
							case 'r': sb.Append('\r'); break;
							case 't': sb.Append('\t'); break;
							case '\\': sb.Append('\\'); break;
							case '\'': sb.Append('\''); break;
							case '"': sb.Append('"'); break;
							default: sb.Append(esc); break;
						}
						continue;
					}
					if (c == quote)
					{
						val = new PyVal { Kind = PyKind.Str, StrVal = sb.ToString() };
						return true;
					}
					sb.Append(c);
				}
				return false;
			}

			private bool ParseNumber(out PyVal val)
			{
				val = null;
				int start = Pos;
				if (s[Pos] == '-' || s[Pos] == '+') Pos++;
				bool hasDigit = false;
				bool hasDot = false;
				while (Pos < s.Length)
				{
					char c = s[Pos];
					if (char.IsDigit(c)) { hasDigit = true; Pos++; }
					else if (c == '.' && !hasDot) { hasDot = true; Pos++; }
					else break;
				}
				if (!hasDigit) return false;
				string token = s.Substring(start, Pos - start);
				if (hasDot)
				{
					double dv;
					if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out dv)) return false;
					val = new PyVal { Kind = PyKind.Float, FloatVal = dv };
					return true;
				}
				long iv;
				if (!long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv)) return false;
				val = new PyVal { Kind = PyKind.Int, IntVal = iv };
				return true;
			}

			private bool ParseSequence(int depth, char openCh, char closeCh, PyKind kind, out PyVal val)
			{
				val = null;
				if (s[Pos] != openCh) return false;
				Pos++;
				List<PyVal> items = new List<PyVal>();
				bool hadComma = false;
				while (true)
				{
					SkipWs();
					if (Pos >= s.Length) return false;
					if (s[Pos] == closeCh)
					{
						Pos++;
						// 单元素无逗号的括号 (x) 在 Python 里是分组而非元组
						if (kind == PyKind.Tuple && items.Count == 1 && !hadComma)
						{
							val = items[0];
							return true;
						}
						val = new PyVal { Kind = kind, Items = items };
						return true;
					}
					PyVal item;
					if (!ParseValue(depth, out item)) return false;
					items.Add(item);
					SkipWs();
					if (Pos < s.Length && s[Pos] == ',')
					{
						hadComma = true;
						Pos++;
						continue;
					}
					if (Pos < s.Length && s[Pos] == closeCh)
					{
						Pos++;
						if (kind == PyKind.Tuple && items.Count == 1 && !hadComma)
						{
							val = items[0];
							return true;
						}
						val = new PyVal { Kind = kind, Items = items };
						return true;
					}
					return false;
				}
			}

			private bool ParseBraceContainer(int depth, out PyVal val)
			{
				val = null;
				if (s[Pos] != '{') return false;
				Pos++;
				SkipWs();
				if (Pos >= s.Length) return false;
				if (s[Pos] == '}')
				{
					Pos++;
					val = new PyVal { Kind = PyKind.Dict, DictItems = new List<KeyValuePair<PyVal, PyVal>>() };
					return true;
				}
				PyVal first;
				if (!ParseValue(depth, out first)) return false;
				SkipWs();
				if (Pos < s.Length && s[Pos] == ':')
				{
					// 字典
					Pos++;
					PyVal firstVal;
					if (!ParseValue(depth, out firstVal)) return false;
					List<KeyValuePair<PyVal, PyVal>> dict = new List<KeyValuePair<PyVal, PyVal>>();
					dict.Add(new KeyValuePair<PyVal, PyVal>(first, firstVal));
					while (true)
					{
						SkipWs();
						if (Pos >= s.Length) return false;
						if (s[Pos] == '}') { Pos++; val = new PyVal { Kind = PyKind.Dict, DictItems = dict }; return true; }
						if (s[Pos] != ',') return false;
						Pos++;
						SkipWs();
						if (Pos < s.Length && s[Pos] == '}') { Pos++; val = new PyVal { Kind = PyKind.Dict, DictItems = dict }; return true; }
						PyVal k, v;
						if (!ParseValue(depth, out k)) return false;
						SkipWs();
						if (Pos >= s.Length || s[Pos] != ':') return false;
						Pos++;
						if (!ParseValue(depth, out v)) return false;
						dict.Add(new KeyValuePair<PyVal, PyVal>(k, v));
					}
				}
				else
				{
					// 集合（按字面量去重计数）
					List<PyVal> setItems = new List<PyVal>();
					HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
					string fk = first.ToPythonRepr();
					if (seen.Add(fk)) setItems.Add(first);
					while (true)
					{
						SkipWs();
						if (Pos >= s.Length) return false;
						if (s[Pos] == '}') { Pos++; val = new PyVal { Kind = PyKind.Set, Items = setItems }; return true; }
						if (s[Pos] != ',') return false;
						Pos++;
						SkipWs();
						if (Pos < s.Length && s[Pos] == '}') { Pos++; val = new PyVal { Kind = PyKind.Set, Items = setItems }; return true; }
						PyVal elem;
						if (!ParseValue(depth, out elem)) return false;
						if (seen.Add(elem.ToPythonRepr())) setItems.Add(elem);
					}
				}
			}
		}
	}
}
