using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Packaging;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AiDesk
{
	internal sealed class ToolExecutionResult
	{
		public string ToolName;
		public bool Success;
		public string Output;
		public string SummaryLine;
		public long ElapsedMs;
	}

	internal sealed class ToolBatchOutcome
	{
		public bool HasToolCalls;
		public string DisplayText;
		public string ObservationPrompt;
		public List<ToolExecutionResult> Results = new List<ToolExecutionResult>();
	}

	/// <summary>
	/// AiDesk 22 合一全能本地工具箱引擎（Tool Calling）：
	/// 文件管理、数据转换、图表绘制、图片/PDF 处理、编码哈希、单位换算、正则测试、剪贴板、系统体检、待办备忘、网页抓取与受限命令执行。
	/// </summary>
	internal static class AgentToolbox
	{
		private static readonly HashSet<string> SafeReadOnlyCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"dir", "where", "whoami", "hostname", "ver", "ipconfig", "systeminfo", "tasklist", "date", "time", "echo", "chcp"
		};

		public static string ToolProtocolInstruction()
		{
			return BuildDynamicToolInstruction(null, true);
		}

		/// <summary>
		/// 动态工具裁剪器（Dynamic Tool Pruning）：
		/// 根据用户提问毫秒级精准筛选最相关的 3~6 个工具注入上下文，纯闲聊不注入工具定义，
		/// 将 4B 模型的 Prompt 预填充 Token 削减 70%+ 并大幅提升工具调用命中率。
		/// </summary>
		public static string BuildDynamicToolInstruction(string userPrompt, bool includeAllFallback)
		{
			string p = (userPrompt ?? "").ToLowerInvariant();
			bool needMath = includeAllFallback || ContainsAny(p, "计算", "算一下", "等于", "开方", "平方", "换算", "进制", "十六进制", "二进制", "温度", "华氏", "摄氏", "几号", "星期", "时间", "倒计时", "几天", "日期", "calc", "sqrt", "hex", "bin");
			bool needFile = includeAllFallback || ContainsAny(p, "文件", "目录", "文件夹", "磁盘", "搜索", "查找", "读取", "写入", "替换", "重命名", "复制", "移动", "压缩", "解压", "zip", "路径", "d:\\", "c:\\", "e:\\");
			bool needMedia = includeAllFallback || ContainsAny(p, "pdf", "图片", "图像", "缩放", "裁剪", "压缩图", "转png", "转jpg", "图表", "柱状图", "折线图", "饼图", "画图", "可视化", "chart");
			bool needData = includeAllFallback || ContainsAny(p, "json", "csv", "统计", "均值", "求和", "哈希", "hash", "md5", "sha256", "base64", "url", "uuid", "正则", "regex", "编码", "解码");
			bool needSys = includeAllFallback || ContainsAny(p, "剪贴板", "粘贴板", "系统信息", "体检", "cpu", "内存", "硬盘", "空间", "ip", "待办", "备忘", "todo", "提醒", "网页", "网址", "http://", "https://", "抓取", "命令", "cmd", "shell", "ipconfig", "工具");

			if (!needMath && !needFile && !needMedia && !needData && !needSys)
			{
				return "";
			}

			StringBuilder sb = new StringBuilder();
			sb.AppendLine("你可以使用以下精选本地工具。调用时输出严格合法 JSON：<tool_call>{\"tool\":\"工具名\",\"args\":{...}}</tool_call>（收到 [工具执行结果] 后再结合结果回答）：");
			if (needMath)
			{
				sb.AppendLine("• calc: {\"expr\":\"(12+8)*sqrt(9)\"} 高精度科学计算");
				sb.AppendLine("• datetime: {\"add_days\":0,\"diff_date\":\"2026-12-31\"} 精确时间/倒计时");
				sb.AppendLine("• unit_convert: {\"value\":100,\"from\":\"km\",\"to\":\"m\"} 长度/重量/温度/存储/进制(dec/hex/bin)换算");
			}
			if (needFile)
			{
				sb.AppendLine("• list_dir: {\"path\":\"D:\\\\目录\"} 浏览目录");
				sb.AppendLine("• read_file: {\"path\":\"路径\",\"start_line\":1,\"end_line\":80} 读文本/代码/Word/Excel/PPT");
				sb.AppendLine("• search_files: {\"dir\":\"目录\",\"pattern\":\"*.py\",\"keyword\":\"关键词\"} 递归搜索");
				sb.AppendLine("• write_file: {\"path\":\"文件名或路径\",\"content\":\"正文\"} 写文件(自动快照)");
				sb.AppendLine("• replace_in_file: {\"path\":\"路径\",\"search\":\"旧\",\"replace\":\"新\",\"regex\":false} 精准替换(自动快照)");
				sb.AppendLine("• file_ops: {\"op\":\"copy|move|mkdir|stat\",\"src\":\"源\",\"dst\":\"目标\"} 文件复制/移动/查哈希");
				sb.AppendLine("• batch_rename: {\"dir\":\"目录\",\"search\":\"旧\",\"replace\":\"新\",\"prefix\":\"\",\"dry_run\":true} 批量重命名");
				sb.AppendLine("• zip_tool: {\"op\":\"compress|extract|list\",\"src\":\"源\",\"dst\":\"目标\"} ZIP压缩解压");
			}
			if (needMedia)
			{
				sb.AppendLine("• pdf_tool: {\"op\":\"info|merge|split|images_to_pdf\",\"input\":\"...\",\"inputs\":[],\"start_page\":1,\"end_page\":2}");
				sb.AppendLine("• image_tool: {\"op\":\"info|resize|convert|compress\",\"input\":\"图片\",\"width\":800,\"height\":600,\"format\":\"png\",\"quality\":85}");
				sb.AppendLine("• chart_tool: {\"type\":\"bar|line|pie\",\"title\":\"标题\",\"labels\":[\"A\",\"B\"],\"values\":[10,20],\"filename\":\"chart.png\"} 生成高清图表");
			}
			if (needData)
			{
				sb.AppendLine("• json_csv_tool: {\"op\":\"format_json|csv_to_json|json_to_csv|csv_stats\",\"text\":\"...\",\"file\":\"可选路径\"}");
				sb.AppendLine("• hash_encode: {\"op\":\"sha256|md5|base64_encode|base64_decode|url_encode|url_decode|uuid\",\"text\":\"...\",\"file\":\"可选\"}");
				sb.AppendLine("• regex_test: {\"pattern\":\"\\\\d+\",\"text\":\"a12b34\",\"replace\":\"可选\"}");
			}
			if (needSys)
			{
				sb.AppendLine("• clipboard_tool: {\"op\":\"get|set\",\"text\":\"内容\"} 剪贴板读写");
				sb.AppendLine("• system_info: {} 查CPU/内存/磁盘空间/局域网IP");
				sb.AppendLine("• todo_note: {\"op\":\"add|list|done|delete\",\"text\":\"待办\",\"id\":1} 本地备忘录");
				sb.AppendLine("• web_fetch: {\"url\":\"https://...\"} 联网抓取网页正文");
				sb.AppendLine("• run_shell: {\"command\":\"ipconfig\"} 执行系统命令(敏感命令弹窗确认)");
			}
			return sb.ToString().Trim();
		}

		private static bool ContainsAny(string text, params string[] keys)
		{
			foreach (string k in keys)
			{
				if (text.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
			}
			return false;
		}

		/// <summary>
		/// 容错 JSON 自修复器：自动修正 4B 模型偶发的未转义 Windows 路径反斜杠、尾随逗号、代码块包裹与缺尾括号。
		/// </summary>
		internal static string RepairToolJson(string rawJson)
		{
			if (string.IsNullOrWhiteSpace(rawJson)) return rawJson ?? "";
			string s = rawJson.Trim();
			// 去除意外的 ```json 包裹
			s = Regex.Replace(s, @"^```(?:json)?\s*", "", RegexOptions.IgnoreCase);
			s = Regex.Replace(s, @"\s*```$", "");
			// 修复 Windows 盘符路径中的单反斜杠 (如 "D:\Codex\test\a.txt" -> "D:\\Codex\\test\\a.txt")
			s = Regex.Replace(s, @"""([A-Za-z]:\\[^""]*)""", delegate(Match pm)
			{
				string inner = pm.Groups[1].Value;
				string escaped = Regex.Replace(inner, @"(?<!\\)\\(?!\\)", @"\\");
				return "\"" + escaped + "\"";
			});
			s = Regex.Replace(s, @"(?<!\\)\\(?![\\""/bfnrtu])", @"\\");
			// 去除对象/数组末尾多余尾逗号
			s = Regex.Replace(s, @",\s*([\}\]])", "$1");
			// 补齐缺失的闭合大括号
			int openBraces = 0;
			bool inStr = false;
			for (int i = 0; i < s.Length; i++)
			{
				if (s[i] == '"' && (i == 0 || s[i - 1] != '\\')) inStr = !inStr;
				if (!inStr)
				{
					if (s[i] == '{') openBraces++;
					else if (s[i] == '}') openBraces--;
				}
			}
			while (openBraces > 0) { s += "}"; openBraces--; }
			return s;
		}

		public static string DescribeAvailableTools()
		{
			return "AiDesk 内置 22 大本地工具箱（对话中直接自然语言提问即可自动调用）：\r\n\r\n" +
				"【数学与计算】\r\n" +
				" 1. calc — 高精度科学计算器（四则/乘方/sqrt/sin/cos/log/pow）\r\n" +
				" 2. datetime — 精确时间、星期、日期加减与倒计时\r\n" +
				" 3. unit_convert — 长度/重量/温度/存储/二进制十六进制全能换算\r\n\r\n" +
				"【文件与归档】\r\n" +
				" 4. list_dir — 浏览本地目录与文件体积\r\n" +
				" 5. read_file — 按行读取文本/代码/Word/Excel/PPT\r\n" +
				" 6. search_files — 递归按文件名与关键词极速搜索\r\n" +
				" 7. write_file — 安全新建/写入文件（自动留存撤销快照）\r\n" +
				" 8. replace_in_file — 文本/正则精准替换（自动留存撤销快照）\r\n" +
				" 9. file_ops — 文件复制、移动重命名、建目录、查体积与 SHA-256\r\n" +
				"10. batch_rename — 文件夹批量重命名（支持先预览再执行）\r\n" +
				"11. zip_tool — 离线 ZIP 压缩、解压与内容预览\r\n\r\n" +
				"【办公、图像与可视化】\r\n" +
				"12. pdf_tool — 离线 PDF 查页数、合并、拆分、多图转 PDF\r\n" +
				"13. image_tool — 离线图片查信息、缩放、转格式、画质压缩\r\n" +
				"14. chart_tool — 毫秒级生成高清柱状图 / 折线图 / 饼图 PNG\r\n\r\n" +
				"【数据与开发效率】\r\n" +
				"15. json_csv_tool — JSON 格式化、CSV↔JSON 互转、CSV 数值统计\r\n" +
				"16. hash_encode — MD5/SHA256 校验、Base64/URL 编解码、UUID 生成\r\n" +
				"17. regex_test — 正则表达式匹配测试、分组提取与替换\r\n\r\n" +
				"【桌面、系统与联网】\r\n" +
				"18. clipboard_tool — 读取或一键写入系统剪贴板\r\n" +
				"19. system_info — 一键体检 CPU/内存/各磁盘剩余空间/局域网 IP\r\n" +
				"20. todo_note — 本地持久化待办清单与备忘录\r\n" +
				"21. web_fetch — 有网时抓取网页正文并剥离脚本样式\r\n" +
				"22. run_shell — 受限命令行执行（只读自动跑，敏感命令弹窗审批）";
		}

		/// <summary>
		/// 0ms 零模型确定性直通快车道（Zero-LLM Fast Path）：
		/// 纯 CPU 下算术、时间、进制/单位换算、系统体检、待办查询完全跳过 4B 推理，1ms 返回 100% 精确结果。
		/// </summary>
		public static string TryInstantFastPath(string appRoot, string userPrompt, bool hasAttachments)
		{
			if (hasAttachments || string.IsNullOrWhiteSpace(userPrompt) || userPrompt.Length > 120)
			{
				return null;
			}
			string p = userPrompt.Trim();
			Stopwatch sw = Stopwatch.StartNew();

			// 1. 直接时间/星期查询
			if (Regex.IsMatch(p, @"^(?:现在几点|当前时间|今天几号|今天星期几|今天是星期几|几点了)[？\?！!。]*$"))
			{
				ToolExecutionResult r = ExecuteDateTime(new Dictionary<string, object>());
				sw.Stop();
				return string.Format("⚡ **极速本地直通 ({0}ms · 100% 精确)**\r\n\r\n{1}", sw.ElapsedMilliseconds, r.Output);
			}

			// 2. 直接系统体检 / 待办查看
			if (Regex.IsMatch(p, @"^(?:系统体检|本机体检|查看本机配置|查看电脑配置|查看磁盘空间|查本机ip)[？\?！!。]*$", RegexOptions.IgnoreCase))
			{
				ToolExecutionResult r = ExecuteSystemInfo();
				sw.Stop();
				return string.Format("⚡ **极速本地直通 ({0}ms · 100% 精确)**\r\n\r\n```\r\n{1}\r\n```", sw.ElapsedMilliseconds, r.Output);
			}
			if (Regex.IsMatch(p, @"^(?:查看待办|待办清单|我的待办|列出待办)[？\?！!。]*$"))
			{
				ToolExecutionResult r = ExecuteTodoNote(appRoot, new Dictionary<string, object> { { "op", "list" } });
				sw.Stop();
				return string.Format("⚡ **极速本地直通 ({0}ms · 100% 精确)**\r\n\r\n{1}", sw.ElapsedMilliseconds, r.Output);
			}

			// 3. 单位或进制直接换算（例如 "255 转 十六进制" / "100 c 转 f" / "1024 mb 转 gb"）
			Match um = Regex.Match(p, @"^(?:把)?\s*([0-9A-Fa-f\.\-]+)\s*(mm|cm|m|km|inch|in|ft|mile|mg|g|kg|t|lb|oz|b|kb|mb|gb|tb|c|f|k|dec|hex|bin|oct|十进制|十六进制|二进制|八进制)?\s*(?:转成?|换算成?|等于多少|to)\s*(mm|cm|m|km|inch|in|ft|mile|mg|g|kg|t|lb|oz|b|kb|mb|gb|tb|c|f|k|dec|hex|bin|oct|十进制|十六进制|二进制|八进制)[？\?！!。]*$", RegexOptions.IgnoreCase);
			if (um.Success)
			{
				string val = um.Groups[1].Value;
				string fromU = NormalizeUnitAlias(um.Groups[2].Value);
				string toU = NormalizeUnitAlias(um.Groups[3].Value);
				if (string.IsNullOrEmpty(fromU) && (toU == "hex" || toU == "bin" || toU == "oct")) fromU = "dec";
				if (!string.IsNullOrEmpty(fromU) && !string.IsNullOrEmpty(toU))
				{
					try
					{
						ToolExecutionResult r = ExecuteUnitConvert(new Dictionary<string, object> { { "value", val }, { "from", fromU }, { "to", toU } });
						sw.Stop();
						return string.Format("⚡ **极速本地直通 ({0}ms · 100% 精确)**\r\n\r\n`{1}`", sw.ElapsedMilliseconds, r.Output);
					}
					catch { }
				}
			}

			// 4. 纯数学表达式或 "算一下 ..."（包含至少一个运算符或科学函数）
			string mathCandidate = Regex.Replace(p, @"^(?:请|帮我)?(?:计算|算一下|求值|算下)\s*", "");
			mathCandidate = Regex.Replace(mathCandidate, @"\s*(?:等于多少|是多少|=|＝|\?|？)+$", "").Trim();
			if (mathCandidate.Length >= 3 && Regex.IsMatch(mathCandidate, @"^[0-9\.\+\-\*/\^%\(\)\s,a-zA-Z]+$") && Regex.IsMatch(mathCandidate, @"[\+\-\*/\^%]|sqrt|sin|cos|tan|log|ln|pow|abs", RegexOptions.IgnoreCase))
			{
				try
				{
					double val = SafeMathEvaluator.Evaluate(mathCandidate);
					string valStr = Math.Abs(val - Math.Round(val)) < 1e-11 ? Math.Round(val).ToString("0", CultureInfo.InvariantCulture) : val.ToString("G15", CultureInfo.InvariantCulture);
					sw.Stop();
					return string.Format("⚡ **极速本地直通 ({0}ms · 100% 精确)**\r\n\r\n`{1}` = **`{2}`**", sw.ElapsedMilliseconds, mathCandidate, valStr);
				}
				catch { }
			}
			return null;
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

		public static ToolBatchOutcome ProcessToolCalls(string appRoot, string modelResponse, Func<string, bool> confirmShellCallback)
		{
			ToolBatchOutcome batch = new ToolBatchOutcome { DisplayText = modelResponse };
			if (string.IsNullOrWhiteSpace(modelResponse))
			{
				return batch;
			}
			MatchCollection matches = Regex.Matches(modelResponse, @"<tool_call>\s*(\{[\s\S]*?\})\s*</tool_call>", RegexOptions.IgnoreCase);
			if (matches.Count == 0)
			{
				return batch;
			}

			batch.HasToolCalls = true;
			string display = modelResponse;
			StringBuilder obs = new StringBuilder();
			obs.AppendLine("[工具执行结果（以下为本机真实执行输出，请据此继续回答或调用下一步工具）]");

			// 多工具并行执行：当模型单轮发出多个无冲突工具调用时并发执行，大幅压低总耗时
			ToolExecutionResult[] results = new ToolExecutionResult[matches.Count];
			bool canParallel = matches.Count > 1 && modelResponse.IndexOf("run_shell", StringComparison.OrdinalIgnoreCase) < 0 && modelResponse.IndexOf("batch_rename", StringComparison.OrdinalIgnoreCase) < 0 && modelResponse.IndexOf("file_ops", StringComparison.OrdinalIgnoreCase) < 0 && modelResponse.IndexOf("write_file", StringComparison.OrdinalIgnoreCase) < 0 && modelResponse.IndexOf("replace_in_file", StringComparison.OrdinalIgnoreCase) < 0;
			if (canParallel)
			{
				System.Threading.Tasks.Task[] tasks = new System.Threading.Tasks.Task[matches.Count];
				for (int i = 0; i < matches.Count; i++)
				{
					int idx = i;
					string rawJson = matches[idx].Groups[1].Value;
					tasks[idx] = System.Threading.Tasks.Task.Factory.StartNew(delegate
					{
						JavaScriptSerializer localSer = new JavaScriptSerializer { MaxJsonLength = 16777216 };
						results[idx] = ExecuteSingleToolJson(appRoot, rawJson, localSer, confirmShellCallback);
					});
				}
				System.Threading.Tasks.Task.WaitAll(tasks);
			}
			else
			{
				JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 16777216 };
				for (int i = 0; i < matches.Count; i++)
				{
					results[i] = ExecuteSingleToolJson(appRoot, matches[i].Groups[1].Value, ser, confirmShellCallback);
				}
			}

			for (int i = 0; i < matches.Count; i++)
			{
				ToolExecutionResult res = results[i];
				batch.Results.Add(res);
				string icon = res.Success ? "🔧" : "⚠️";
				string badge = string.Format("\r\n\r\n{0} **工具 `{1}`** ({2}ms)：{3}", icon, res.ToolName, res.ElapsedMs, res.SummaryLine);
				display = display.Replace(matches[i].Value, badge);
				obs.AppendFormat("\r\n--- 工具: {0} ({1}, {2}ms) ---\r\n{3}\r\n", res.ToolName, res.Success ? "成功" : "失败", res.ElapsedMs, Truncate(res.Output, 3500));
			}

			batch.DisplayText = display.Trim();
			batch.ObservationPrompt = obs.ToString().Trim();
			return batch;
		}

		internal static ToolExecutionResult ExecuteSingleToolJson(string appRoot, string json, JavaScriptSerializer ser, Func<string, bool> confirmShellCallback)
		{
			Stopwatch sw = Stopwatch.StartNew();
			ToolExecutionResult res = new ToolExecutionResult { ToolName = "unknown", Success = false };
			try
			{
				string repairedJson = RepairToolJson(json);
				Dictionary<string, object> obj = ser.DeserializeObject(repairedJson) as Dictionary<string, object>;
				if (obj == null) throw new InvalidOperationException("tool_call JSON 格式无效。");
				string tool = GetStr(obj, "tool").Trim().ToLowerInvariant();
				if (string.IsNullOrEmpty(tool)) tool = GetStr(obj, "name").Trim().ToLowerInvariant();
				res.ToolName = string.IsNullOrEmpty(tool) ? "unknown" : tool;
				Dictionary<string, object> args = (obj.ContainsKey("args") ? obj["args"] as Dictionary<string, object> : null)
					?? (obj.ContainsKey("arguments") ? obj["arguments"] as Dictionary<string, object> : null)
					?? obj;

				switch (tool)
				{
					case "calc":
						string expr = GetStr(args, "expr");
						if (string.IsNullOrWhiteSpace(expr)) expr = GetStr(args, "expression");
						double val = SafeMathEvaluator.Evaluate(expr);
						string valStr = Math.Abs(val - Math.Round(val)) < 1e-11 ? Math.Round(val).ToString("0", CultureInfo.InvariantCulture) : val.ToString("G15", CultureInfo.InvariantCulture);
						res.Success = true;
						res.Output = expr + " = " + valStr;
						res.SummaryLine = "`" + expr + "` = **`" + valStr + "`**";
						break;

					case "datetime":
						res = ExecuteDateTime(args);
						break;

					case "unit_convert":
						res = ExecuteUnitConvert(args);
						break;

					case "hash_encode":
						res = ExecuteHashEncode(args);
						break;

					case "regex_test":
						res = ExecuteRegexTest(args);
						break;

					case "json_csv_tool":
						res = ExecuteJsonCsvTool(args);
						break;

					case "chart_tool":
						res = ExecuteChartTool(appRoot, args);
						break;

					case "list_dir":
						res = ExecuteListDir(args);
						break;

					case "read_file":
						res = ExecuteReadFile(args);
						break;

					case "search_files":
						res = ExecuteSearchFiles(args);
						break;

					case "write_file":
						res = ExecuteWriteFile(appRoot, args);
						break;

					case "replace_in_file":
						res = ExecuteReplaceInFile(appRoot, args);
						break;

					case "file_ops":
						res = ExecuteFileOps(appRoot, args);
						break;

					case "batch_rename":
						res = ExecuteBatchRename(args);
						break;

					case "zip_tool":
						res = ExecuteZipTool(appRoot, args);
						break;

					case "pdf_tool":
						res = ExecutePdfTool(appRoot, args);
						break;

					case "image_tool":
						res = ExecuteImageTool(appRoot, args);
						break;

					case "clipboard_tool":
						res = ExecuteClipboardTool(args);
						break;

					case "system_info":
						res = ExecuteSystemInfo();
						break;

					case "todo_note":
						res = ExecuteTodoNote(appRoot, args);
						break;

					case "web_fetch":
						res = ExecuteWebFetch(args);
						break;

					case "run_shell":
						res = ExecuteRunShell(args, confirmShellCallback);
						break;

					default:
						ToolExecutionResult customRes = TryExecuteCustomPluginTool(appRoot, tool, args, confirmShellCallback);
						if (customRes != null)
						{
							res = customRes;
							break;
						}
						throw new InvalidOperationException("未知工具名称：" + tool);
				}
			}
			catch (Exception ex)
			{
				res.Success = false;
				res.Output = ex.Message;
				res.SummaryLine = ex.Message;
			}
			sw.Stop();
			res.ElapsedMs = sw.ElapsedMilliseconds;
			return res;
		}

		/// <summary>
		/// 热插拔用户自定义工具加载器：在 data\tools\ 下放入 &lt;工具名&gt;.json 即可无需重编译动态扩展无限工具。
		/// 格式示例：{"name":"ping_local","type":"shell","command":"echo hello {{arg}}","readonly":true}
		/// </summary>
		private static ToolExecutionResult TryExecuteCustomPluginTool(string appRoot, string toolName, Dictionary<string, object> args, Func<string, bool> confirmShellCallback)
		{
			if (string.IsNullOrWhiteSpace(appRoot) || string.IsNullOrWhiteSpace(toolName)) return null;
			string pluginPath = Path.Combine(appRoot, "data", "tools", toolName + ".json");
			if (!File.Exists(pluginPath)) return null;
			JavaScriptSerializer ser = new JavaScriptSerializer();
			Dictionary<string, object> def = ser.DeserializeObject(File.ReadAllText(pluginPath, Encoding.UTF8)) as Dictionary<string, object>;
			if (def == null) return null;
			string cmdTemplate = GetStr(def, "command");
			if (string.IsNullOrWhiteSpace(cmdTemplate)) throw new InvalidOperationException("自定义工具缺少 command 字段：" + toolName);
			string resolvedCmd = cmdTemplate;
			if (args != null)
			{
				foreach (KeyValuePair<string, object> kv in args)
				{
					resolvedCmd = resolvedCmd.Replace("{{" + kv.Key + "}}", Convert.ToString(kv.Value ?? ""));
				}
			}
			bool isReadOnly = GetBool(def, "readonly", false);
			if (!isReadOnly)
			{
				bool ok = (confirmShellCallback != null) && confirmShellCallback("[自定义工具:" + toolName + "] " + resolvedCmd);
				if (!ok) return new ToolExecutionResult { ToolName = toolName, Success = false, Output = "用户拒绝执行自定义工具：" + toolName, SummaryLine = "已拦截自定义工具 `" + toolName + "`" };
			}
			using (ProcessJob job = new ProcessJob())
			using (Process p = new Process())
			{
				p.StartInfo = new ProcessStartInfo { FileName = "cmd.exe", Arguments = "/c " + resolvedCmd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
				p.Start();
				job.Assign(p);
				string outText = (p.StandardOutput.ReadToEnd() + "\r\n" + p.StandardError.ReadToEnd()).Trim();
				if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } throw new TimeoutException("自定义工具执行超时。"); }
				return new ToolExecutionResult { ToolName = toolName, Success = (p.ExitCode == 0), Output = Truncate(outText, 3000), SummaryLine = string.Format("自定义工具 `{0}` 完成 (ExitCode={1})", toolName, p.ExitCode) };
			}
		}

		// =========================================================================
		// 时间、单位换算、哈希编码、正则、JSON/CSV、图表绘制
		// =========================================================================

		private static ToolExecutionResult ExecuteDateTime(Dictionary<string, object> args)
		{
			int addDays = GetInt(args, "add_days", 0);
			DateTime now = DateTime.Now;
			DateTime target = now.AddDays(addDays);
			string[] weekdays = new string[] { "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六" };
			string info = string.Format("当前时间：{0:yyyy-MM-dd HH:mm:ss} ({1})", now, weekdays[(int)now.DayOfWeek]);
			if (addDays != 0)
			{
				info += string.Format("；偏移 {0} 天后：{1:yyyy-MM-dd} ({2})", addDays, target, weekdays[(int)target.DayOfWeek]);
			}
			string diffDateStr = GetStr(args, "diff_date");
			DateTime parsedDiff;
			if (!string.IsNullOrWhiteSpace(diffDateStr) && DateTime.TryParse(diffDateStr, out parsedDiff))
			{
				int days = (int)Math.Round((parsedDiff.Date - now.Date).TotalDays);
				info += string.Format("；距离 {0:yyyy-MM-dd} 相差 {1} 天", parsedDiff, days);
			}
			return new ToolExecutionResult { ToolName = "datetime", Success = true, Output = info, SummaryLine = info };
		}

		private static ToolExecutionResult ExecuteUnitConvert(Dictionary<string, object> args)
		{
			string from = GetStr(args, "from").Trim().ToLowerInvariant();
			string to = GetStr(args, "to").Trim().ToLowerInvariant();
			string rawVal = GetStr(args, "value").Trim();
			if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to)) throw new InvalidOperationException("缺少 from 或 to 单位。");

			// 进制换算: bin / oct / dec / hex
			if ((from == "bin" || from == "oct" || from == "dec" || from == "hex") && (to == "bin" || to == "oct" || to == "dec" || to == "hex"))
			{
				int fromBase = from == "bin" ? 2 : (from == "oct" ? 8 : (from == "hex" ? 16 : 10));
				int toBase = to == "bin" ? 2 : (to == "oct" ? 8 : (to == "hex" ? 16 : 10));
				string cleaned = rawVal.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || rawVal.StartsWith("0b", StringComparison.OrdinalIgnoreCase) ? rawVal.Substring(2) : rawVal;
				long num = Convert.ToInt64(cleaned, fromBase);
				string conv = Convert.ToString(num, toBase).ToUpperInvariant();
				string resStr = string.Format("{0} ({1}) = {2} ({3})", rawVal, from, conv, to);
				return new ToolExecutionResult { ToolName = "unit_convert", Success = true, Output = resStr, SummaryLine = resStr };
			}

			double v;
			if (!double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
				throw new InvalidOperationException("无效数值：" + rawVal);

			// 温度换算
			if ((from == "c" || from == "f" || from == "k") && (to == "c" || to == "f" || to == "k"))
			{
				double celsius = from == "c" ? v : (from == "f" ? (v - 32.0) * 5.0 / 9.0 : (v - 273.15));
				double outTemp = to == "c" ? celsius : (to == "f" ? (celsius * 9.0 / 5.0 + 32.0) : (celsius + 273.15));
				string s = string.Format(CultureInfo.InvariantCulture, "{0} {1} = {2:G10} {3}", v, from.ToUpperInvariant(), outTemp, to.ToUpperInvariant());
				return new ToolExecutionResult { ToolName = "unit_convert", Success = true, Output = s, SummaryLine = s };
			}

			Dictionary<string, double> len = new Dictionary<string, double> { { "mm", 0.001 }, { "cm", 0.01 }, { "m", 1.0 }, { "km", 1000.0 }, { "inch", 0.0254 }, { "in", 0.0254 }, { "ft", 0.3048 }, { "mile", 1609.344 } };
			Dictionary<string, double> wt = new Dictionary<string, double> { { "mg", 0.001 }, { "g", 1.0 }, { "kg", 1000.0 }, { "t", 1000000.0 }, { "lb", 453.59237 }, { "oz", 28.349523 } };
			Dictionary<string, double> data = new Dictionary<string, double> { { "b", 1.0 }, { "kb", 1024.0 }, { "mb", 1048576.0 }, { "gb", 1073741824.0 }, { "tb", 1099511627776.0 } };

			Dictionary<string, double>[] groups = new Dictionary<string, double>[] { len, wt, data };
			foreach (Dictionary<string, double> g in groups)
			{
				if (g.ContainsKey(from) && g.ContainsKey(to))
				{
					double result = v * g[from] / g[to];
					string s = string.Format(CultureInfo.InvariantCulture, "{0} {1} = {2:G12} {3}", v, from, result, to);
					return new ToolExecutionResult { ToolName = "unit_convert", Success = true, Output = s, SummaryLine = s };
				}
			}
			throw new InvalidOperationException("暂不支持该单位组合换算：" + from + " -> " + to);
		}

		private static ToolExecutionResult ExecuteHashEncode(Dictionary<string, object> args)
		{
			string op = GetStr(args, "op").Trim().ToLowerInvariant();
			string text = GetStr(args, "text");
			string file = GetStr(args, "file");
			string result;

			if (op == "uuid")
			{
				result = Guid.NewGuid().ToString();
			}
			else if (op == "base64_encode")
			{
				result = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
			}
			else if (op == "base64_decode")
			{
				result = Encoding.UTF8.GetString(Convert.FromBase64String(text));
			}
			else if (op == "url_encode")
			{
				result = Uri.EscapeDataString(text);
			}
			else if (op == "url_decode")
			{
				result = Uri.UnescapeDataString(text);
			}
			else if (op == "md5" || op == "sha256")
			{
				byte[] bytes = (!string.IsNullOrWhiteSpace(file) && File.Exists(file))
					? File.ReadAllBytes(file)
					: Encoding.UTF8.GetBytes(text);
				using (HashAlgorithm alg = (op == "md5") ? (HashAlgorithm)MD5.Create() : SHA256.Create())
				{
					byte[] hash = alg.ComputeHash(bytes);
					result = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
				}
			}
			else
			{
				throw new InvalidOperationException("不支持的 hash_encode 操作：" + op);
			}
			return new ToolExecutionResult { ToolName = "hash_encode", Success = true, Output = result, SummaryLine = op + " → `" + Truncate(result, 80) + "`" };
		}

		private static ToolExecutionResult ExecuteRegexTest(Dictionary<string, object> args)
		{
			string pattern = GetStr(args, "pattern");
			string text = GetStr(args, "text");
			if (string.IsNullOrEmpty(pattern)) throw new InvalidOperationException("缺少 pattern 参数。");
			Regex rx = new Regex(pattern, RegexOptions.Multiline);
			if (args.ContainsKey("replace") && args["replace"] != null)
			{
				string replaced = rx.Replace(text, Convert.ToString(args["replace"]));
				return new ToolExecutionResult { ToolName = "regex_test", Success = true, Output = replaced, SummaryLine = "正则替换完成" };
			}
			MatchCollection mc = rx.Matches(text);
			StringBuilder sb = new StringBuilder();
			sb.AppendFormat("共匹配 {0} 处：\r\n", mc.Count);
			for (int i = 0; i < Math.Min(30, mc.Count); i++)
			{
				sb.AppendFormat("[{0}] \"{1}\" (pos={2})\r\n", i + 1, mc[i].Value, mc[i].Index);
			}
			return new ToolExecutionResult { ToolName = "regex_test", Success = true, Output = sb.ToString().Trim(), SummaryLine = string.Format("正则命中 {0} 处", mc.Count) };
		}

		private static ToolExecutionResult ExecuteJsonCsvTool(Dictionary<string, object> args)
		{
			string op = GetStr(args, "op").Trim().ToLowerInvariant();
			string text = GetStr(args, "text");
			string file = GetStr(args, "file");
			if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(file) && File.Exists(file))
			{
				text = File.ReadAllText(file, Encoding.UTF8);
			}
			JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 33554432 };

			if (op == "format_json")
			{
				object parsed = ser.DeserializeObject(text);
				string pretty = PrettyFormatJson(ser.Serialize(parsed));
				return new ToolExecutionResult { ToolName = "json_csv_tool", Success = true, Output = Truncate(pretty, 3500), SummaryLine = "JSON 校验并格式化成功" };
			}
			if (op == "csv_to_json" || op == "csv_stats")
			{
				string[] lines = (text ?? "").Replace("\r\n", "\n").Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
				if (lines.Length < 2) throw new InvalidOperationException("CSV 至少需要表头和 1 行数据。");
				string[] headers = SplitCsvLine(lines[0]);
				List<Dictionary<string, string>> rows = new List<Dictionary<string, string>>();
				for (int i = 1; i < lines.Length; i++)
				{
					string[] cols = SplitCsvLine(lines[i]);
					Dictionary<string, string> row = new Dictionary<string, string>();
					for (int c = 0; c < headers.Length; c++) row[headers[c]] = (c < cols.Length) ? cols[c] : "";
					rows.Add(row);
				}
				if (op == "csv_to_json")
				{
					string outJson = PrettyFormatJson(ser.Serialize(rows));
					return new ToolExecutionResult { ToolName = "json_csv_tool", Success = true, Output = Truncate(outJson, 3500), SummaryLine = string.Format("CSV 转 JSON 完成（{0} 行）", rows.Count) };
				}
				StringBuilder sb = new StringBuilder();
				sb.AppendFormat("CSV 统计：共 {0} 行 × {1} 列（列名：{2}）\r\n", rows.Count, headers.Length, string.Join(", ", headers));
				foreach (string h in headers)
				{
					List<double> nums = new List<double>();
					foreach (Dictionary<string, string> r in rows)
					{
						double dv;
						if (double.TryParse(r[h], NumberStyles.Float, CultureInfo.InvariantCulture, out dv)) nums.Add(dv);
					}
					if (nums.Count > 0)
					{
						sb.AppendFormat("- 列 [{0}]：有效数 {1}，求和={2:G10}，均值={3:G8}，最小={4:G10}，最大={5:G10}\r\n", h, nums.Count, nums.Sum(), nums.Average(), nums.Min(), nums.Max());
					}
				}
				return new ToolExecutionResult { ToolName = "json_csv_tool", Success = true, Output = sb.ToString().Trim(), SummaryLine = string.Format("CSV 统计完成（{0} 行 × {1} 列）", rows.Count, headers.Length) };
			}
			if (op == "json_to_csv")
			{
				object[] arr = ser.DeserializeObject(text) as object[];
				if (arr == null || arr.Length == 0) throw new InvalidOperationException("json_to_csv 需要非空 JSON 对象数组。");
				List<string> cols = new List<string>();
				foreach (object item in arr)
				{
					Dictionary<string, object> d = item as Dictionary<string, object>;
					if (d == null) continue;
					foreach (string k in d.Keys) if (!cols.Contains(k)) cols.Add(k);
				}
				StringBuilder sb = new StringBuilder();
				sb.AppendLine(string.Join(",", cols.ToArray()));
				foreach (object item in arr)
				{
					Dictionary<string, object> d = item as Dictionary<string, object>;
					if (d == null) continue;
					List<string> vals = new List<string>();
					foreach (string k in cols)
					{
						string s = d.ContainsKey(k) && d[k] != null ? Convert.ToString(d[k]) : "";
						if (s.IndexOf(',') >= 0 || s.IndexOf('"') >= 0) s = "\"" + s.Replace("\"", "\"\"") + "\"";
						vals.Add(s);
					}
					sb.AppendLine(string.Join(",", vals.ToArray()));
				}
				return new ToolExecutionResult { ToolName = "json_csv_tool", Success = true, Output = Truncate(sb.ToString().Trim(), 3500), SummaryLine = string.Format("JSON 转 CSV 完成（{0} 行）", arr.Length) };
			}
			throw new InvalidOperationException("不支持的 json_csv_tool 操作：" + op);
		}

		private static ToolExecutionResult ExecuteChartTool(string appRoot, Dictionary<string, object> args)
		{
			string chartType = GetStr(args, "type").Trim().ToLowerInvariant();
			if (string.IsNullOrEmpty(chartType)) chartType = "bar";
			string title = GetStr(args, "title");
			if (string.IsNullOrWhiteSpace(title)) title = "数据图表";
			string filename = GetStr(args, "filename");
			if (string.IsNullOrWhiteSpace(filename)) filename = "chart_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png";
			if (!filename.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) filename += ".png";

			List<string> labels = new List<string>();
			List<double> values = new List<double>();
			object lObj, vObj;
			if (args.TryGetValue("labels", out lObj) && lObj is object[])
				foreach (object x in (object[])lObj) labels.Add(Convert.ToString(x ?? ""));
			if (args.TryGetValue("values", out vObj) && vObj is object[])
				foreach (object x in (object[])vObj) values.Add(Convert.ToDouble(x, CultureInfo.InvariantCulture));
			if (values.Count == 0) throw new InvalidOperationException("chart_tool 缺少有效的 values 数值数组。");
			while (labels.Count < values.Count) labels.Add("项" + (labels.Count + 1));

			string exportDir = Path.Combine(appRoot, "data", "exports");
			Directory.CreateDirectory(exportDir);
			string outPath = Path.Combine(exportDir, Path.GetFileName(filename));

			Color[] palette = new Color[]
			{
				Color.FromArgb(59, 130, 246), Color.FromArgb(16, 185, 129), Color.FromArgb(245, 158, 11),
				Color.FromArgb(239, 68, 68), Color.FromArgb(139, 92, 246), Color.FromArgb(6, 182, 212)
			};

			using (Bitmap bmp = new Bitmap(960, 560))
			using (Graphics g = Graphics.FromImage(bmp))
			using (Font titleFont = new Font("Microsoft YaHei UI", 16f, FontStyle.Bold))
			using (Font labelFont = new Font("Microsoft YaHei UI", 10f))
			using (Pen axisPen = new Pen(Color.FromArgb(100, 116, 139), 2f))
			using (Pen gridPen = new Pen(Color.FromArgb(226, 232, 240), 1f))
			{
				g.SmoothingMode = SmoothingMode.AntiAlias;
				g.Clear(Color.White);
				SizeF ts = g.MeasureString(title, titleFont);
				g.DrawString(title, titleFont, Brushes.Black, (bmp.Width - ts.Width) / 2f, 20f);

				if (chartType == "pie")
				{
					double sum = values.Sum(delegate(double d) { return Math.Max(0, d); });
					if (sum <= 0) sum = 1;
					Rectangle pieRect = new Rectangle(110, 95, 360, 360);
					float startAngle = -90f;
					for (int i = 0; i < values.Count; i++)
					{
						float sweep = (float)(Math.Max(0, values[i]) / sum * 360.0);
						using (Brush b = new SolidBrush(palette[i % palette.Length]))
						{
							g.FillPie(b, pieRect, startAngle, sweep);
							g.FillRectangle(b, 530, 110 + i * 34, 18, 18);
						}
						g.DrawString(string.Format("{0}: {1:G6} ({2:F1}%)", labels[i], values[i], Math.Max(0, values[i]) * 100.0 / sum), labelFont, Brushes.Black, 558, 108 + i * 34);
						startAngle += sweep;
					}
				}
				else
				{
					int left = 80, top = 75, right = 910, bottom = 485;
					int plotW = right - left, plotH = bottom - top;
					double maxVal = Math.Max(1.0, values.Max() * 1.15);
					for (int k = 0; k <= 5; k++)
					{
						int y = bottom - (int)(plotH * k / 5.0);
						g.DrawLine(gridPen, left, y, right, y);
						g.DrawString((maxVal * k / 5.0).ToString("G4", CultureInfo.InvariantCulture), labelFont, Brushes.DimGray, 16, y - 8);
					}
					g.DrawLine(axisPen, left, top, left, bottom);
					g.DrawLine(axisPen, left, bottom, right, bottom);

					float step = (float)plotW / values.Count;
					PointF[] linePts = new PointF[values.Count];
					for (int i = 0; i < values.Count; i++)
					{
						float cx = left + step * (i + 0.5f);
						float h = (float)(Math.Max(0, values[i]) / maxVal * plotH);
						float y = bottom - h;
						linePts[i] = new PointF(cx, y);
						if (chartType == "bar")
						{
							float bw = Math.Max(14f, Math.Min(64f, step * 0.58f));
							using (Brush b = new SolidBrush(palette[i % palette.Length]))
							{
								g.FillRectangle(b, cx - bw / 2f, y, bw, h);
							}
						}
						string vs = values[i].ToString("G6", CultureInfo.InvariantCulture);
						SizeF vsz = g.MeasureString(vs, labelFont);
						g.DrawString(vs, labelFont, Brushes.Black, cx - vsz.Width / 2f, y - 22f);
						SizeF lsz = g.MeasureString(labels[i], labelFont);
						g.DrawString(labels[i], labelFont, Brushes.Black, cx - lsz.Width / 2f, bottom + 10f);
					}
					if (chartType == "line" && linePts.Length >= 2)
					{
						using (Pen lp = new Pen(palette[0], 3f)) g.DrawLines(lp, linePts);
						foreach (PointF pt in linePts) g.FillEllipse(Brushes.DodgerBlue, pt.X - 5, pt.Y - 5, 10, 10);
					}
				}
				bmp.Save(outPath, ImageFormat.Png);
			}
			return new ToolExecutionResult { ToolName = "chart_tool", Success = true, Output = "已生成高清图表：" + outPath, SummaryLine = "已生成 " + chartType + " 图表 `" + outPath + "`" };
		}

		// =========================================================================
		// 文件管理、批量重命名、ZIP 压缩解压、图片处理、剪贴板、系统体检、待办备忘
		// =========================================================================

		private static ToolExecutionResult ExecuteReplaceInFile(string appRoot, Dictionary<string, object> args)
		{
			string path = GetStr(args, "path");
			string search = GetStr(args, "search");
			string replace = GetStr(args, "replace");
			bool useRegex = GetBool(args, "regex", false);
			if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new FileNotFoundException("文件不存在：" + path);
			if (string.IsNullOrEmpty(search)) throw new InvalidOperationException("缺少 search 参数。");

			string content = File.ReadAllText(path, Encoding.UTF8);
			int count;
			string updated;
			if (useRegex)
			{
				Regex rx = new Regex(search, RegexOptions.Multiline);
				count = rx.Matches(content).Count;
				updated = rx.Replace(content, replace ?? "");
			}
			else
			{
				count = 0;
				int idx = 0;
				while ((idx = content.IndexOf(search, idx, StringComparison.Ordinal)) >= 0) { count++; idx += search.Length; }
				updated = content.Replace(search, replace ?? "");
			}
			if (count == 0) throw new InvalidOperationException("未在文件中找到匹配内容：" + Truncate(search, 60));
			CodeAgent.SaveCodeSnapshot(appRoot, path);
			File.WriteAllText(path, updated, new UTF8Encoding(false));
			return new ToolExecutionResult { ToolName = "replace_in_file", Success = true, Output = string.Format("已在 {0} 中完成 {1} 处替换", path, count), SummaryLine = string.Format("替换 `{0}` 共 {1} 处", Path.GetFileName(path), count) };
		}

		private static ToolExecutionResult ExecuteFileOps(string appRoot, Dictionary<string, object> args)
		{
			string op = GetStr(args, "op").Trim().ToLowerInvariant();
			string src = GetStr(args, "src");
			string dst = GetStr(args, "dst");
			if (op == "mkdir")
			{
				string target = string.IsNullOrWhiteSpace(dst) ? src : dst;
				Directory.CreateDirectory(target);
				return new ToolExecutionResult { ToolName = "file_ops", Success = true, Output = "已创建目录：" + target, SummaryLine = "创建目录 `" + target + "`" };
			}
			if (op == "stat")
			{
				if (!File.Exists(src)) throw new FileNotFoundException("文件不存在：" + src);
				FileInfo fi = new FileInfo(src);
				string sha;
				using (SHA256 s256 = SHA256.Create())
				using (FileStream fs = File.OpenRead(src))
					sha = BitConverter.ToString(s256.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
				string info = string.Format("文件：{0} | 大小：{1:N0} 字节 ({2:N2} KB) | 修改时间：{3:yyyy-MM-dd HH:mm:ss} | SHA-256：{4}", fi.Name, fi.Length, fi.Length / 1024.0, fi.LastWriteTime, sha);
				return new ToolExecutionResult { ToolName = "file_ops", Success = true, Output = info, SummaryLine = string.Format("`{0}` ({1:N1} KB)", fi.Name, fi.Length / 1024.0) };
			}
			if (op == "copy")
			{
				if (!File.Exists(src)) throw new FileNotFoundException("源文件不存在：" + src);
				string dir = Path.GetDirectoryName(dst);
				if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
				CodeAgent.SaveCodeSnapshot(appRoot, dst);
				File.Copy(src, dst, true);
				return new ToolExecutionResult { ToolName = "file_ops", Success = true, Output = "已复制 " + src + " -> " + dst, SummaryLine = "已复制到 `" + dst + "`" };
			}
			if (op == "move")
			{
				if (!File.Exists(src)) throw new FileNotFoundException("源文件不存在：" + src);
				string dir = Path.GetDirectoryName(dst);
				if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
				CodeAgent.SaveCodeSnapshot(appRoot, dst);
				if (File.Exists(dst)) File.Delete(dst);
				File.Move(src, dst);
				return new ToolExecutionResult { ToolName = "file_ops", Success = true, Output = "已移动 " + src + " -> " + dst, SummaryLine = "已移动到 `" + dst + "`" };
			}
			throw new InvalidOperationException("不支持的 file_ops 操作：" + op);
		}

		private static ToolExecutionResult ExecuteBatchRename(Dictionary<string, object> args)
		{
			string dir = GetStr(args, "dir");
			string search = GetStr(args, "search");
			string replace = GetStr(args, "replace");
			string prefix = GetStr(args, "prefix");
			bool dryRun = GetBool(args, "dry_run", true);
			if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) throw new DirectoryNotFoundException("目录不存在：" + dir);

			StringBuilder sb = new StringBuilder();
			int count = 0;
			foreach (string file in Directory.GetFiles(dir))
			{
				string name = Path.GetFileName(file);
				string newName = name;
				if (!string.IsNullOrEmpty(search)) newName = newName.Replace(search, replace ?? "");
				if (!string.IsNullOrEmpty(prefix) && !newName.StartsWith(prefix, StringComparison.Ordinal)) newName = prefix + newName;
				if (!string.Equals(name, newName, StringComparison.Ordinal))
				{
					string dst = Path.Combine(dir, newName);
					if (!dryRun && !File.Exists(dst)) File.Move(file, dst);
					sb.AppendFormat("{0} -> {1}\r\n", name, newName);
					count++;
				}
			}
			string modeTag = dryRun ? "预览模式(dry_run=true，未实际修改)" : "已执行重命名";
			return new ToolExecutionResult
			{
				ToolName = "batch_rename",
				Success = true,
				Output = modeTag + "，共涉及 " + count + " 个文件：\r\n" + sb.ToString().Trim(),
				SummaryLine = string.Format("{0}：{1} 个文件", modeTag, count)
			};
		}

		private static ToolExecutionResult ExecuteZipTool(string appRoot, Dictionary<string, object> args)
		{
			string op = GetStr(args, "op").Trim().ToLowerInvariant();
			string src = GetStr(args, "src");
			string dst = GetStr(args, "dst");
			string pyExe = CodeAgent.FindBundledPython(appRoot);
			if (string.IsNullOrEmpty(pyExe)) throw new InvalidOperationException("未找到内置 Python 运行时。");

			string tmpPy = Path.Combine(Path.GetTempPath(), "aidesk_zip_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".py");
			string pyCode = @"
import sys, os, zipfile
op, src, dst = sys.argv[1], sys.argv[2], sys.argv[3]
if op == 'list':
    with zipfile.ZipFile(src, 'r') as z:
        names = z.namelist()
        print(f'共 {len(names)} 项:\n' + '\n'.join(names[:60]))
elif op == 'extract':
    os.makedirs(dst, exist_ok=True)
    with zipfile.ZipFile(src, 'r') as z:
        z.extractall(dst)
        print(f'已解压 {len(z.namelist())} 个文件到: {dst}')
elif op == 'compress':
    os.makedirs(os.path.dirname(os.path.abspath(dst)), exist_ok=True)
    cnt = 0
    with zipfile.ZipFile(dst, 'w', zipfile.ZIP_DEFLATED) as z:
        if os.path.isdir(src):
            for r, _, fs in os.walk(src):
                for f in fs:
                    fp = os.path.join(r, f)
                    z.write(fp, os.path.relpath(fp, src))
                    cnt += 1
        else:
            z.write(src, os.path.basename(src))
            cnt = 1
    print(f'已打包 {cnt} 个文件到: {dst} ({os.path.getsize(dst)/1024:.1f} KB)')
else:
    raise RuntimeError('不支持的 zip_tool 操作: ' + op)
";
			try
			{
				File.WriteAllText(tmpPy, pyCode, new UTF8Encoding(false));
				string outStr = RunBundledPython(pyExe, new string[] { tmpPy, op, src, dst ?? "" }, 20000);
				return new ToolExecutionResult { ToolName = "zip_tool", Success = true, Output = outStr, SummaryLine = Truncate(outStr.Replace("\r\n", " "), 90) };
			}
			finally { try { if (File.Exists(tmpPy)) File.Delete(tmpPy); } catch { } }
		}

		private static ToolExecutionResult ExecuteImageTool(string appRoot, Dictionary<string, object> args)
		{
			string pyExe = CodeAgent.FindBundledPython(appRoot);
			if (string.IsNullOrEmpty(pyExe)) throw new InvalidOperationException("未找到内置 Python 运行时。");
			string exportDir = Path.Combine(appRoot, "data", "exports");
			Directory.CreateDirectory(exportDir);
			string argsJson = new JavaScriptSerializer().Serialize(args);
			string tmpPy = Path.Combine(Path.GetTempPath(), "aidesk_img_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".py");
			string pyCode = @"
import sys, os, json
from PIL import Image
args = json.loads(sys.argv[1])
export_dir = sys.argv[2]
op = str(args.get('op', 'info')).lower()
inp = args.get('input', '')
im = Image.open(inp)
if op == 'info':
    print(f'图片: {os.path.basename(inp)} | 尺寸: {im.width}x{im.height} | 模式: {im.mode} | 格式: {im.format} | 大小: {os.path.getsize(inp)/1024:.1f} KB')
elif op == 'resize':
    w = int(args.get('width', im.width))
    h = int(args.get('height', im.height))
    out = args.get('output') or os.path.join(export_dir, f'resized_{w}x{h}_{os.path.basename(inp)}')
    im.resize((w, h), Image.LANCZOS).save(out)
    print(f'已缩放至 {w}x{h}: {out}')
elif op == 'convert' or op == 'compress':
    fmt = str(args.get('format', 'jpg' if op == 'compress' else 'png')).lower().lstrip('.')
    q = int(args.get('quality', 82))
    stem = os.path.splitext(os.path.basename(inp))[0]
    out = args.get('output') or os.path.join(export_dir, f'{stem}_{op}.{fmt}')
    if fmt in ('jpg', 'jpeg'):
        im.convert('RGB').save(out, 'JPEG', quality=q, optimize=True)
    else:
        im.save(out, quality=q)
    print(f'已输出图片 ({os.path.getsize(out)/1024:.1f} KB): {out}')
else:
    raise RuntimeError('不支持的 image_tool 操作: ' + op)
";
			try
			{
				File.WriteAllText(tmpPy, pyCode, new UTF8Encoding(false));
				string outStr = RunBundledPython(pyExe, new string[] { tmpPy, argsJson, exportDir }, 15000);
				return new ToolExecutionResult { ToolName = "image_tool", Success = true, Output = outStr, SummaryLine = outStr };
			}
			finally { try { if (File.Exists(tmpPy)) File.Delete(tmpPy); } catch { } }
		}

		private static ToolExecutionResult ExecuteClipboardTool(Dictionary<string, object> args)
		{
			string op = GetStr(args, "op").Trim().ToLowerInvariant();
			string text = GetStr(args, "text");
			string result = "";
			Exception threadEx = null;
			Thread t = new Thread((ThreadStart)delegate
			{
				try
				{
					if (op == "set")
					{
						Clipboard.SetText(text ?? "");
						result = "已将 " + (text ?? "").Length + " 字写入系统剪贴板。";
					}
					else
					{
						result = Clipboard.ContainsText() ? Clipboard.GetText() : "(当前剪贴板无文本内容)";
					}
				}
				catch (Exception ex) { threadEx = ex; }
			});
			t.SetApartmentState(ApartmentState.STA);
			t.Start();
			t.Join(3000);
			if (threadEx != null) throw threadEx;
			return new ToolExecutionResult { ToolName = "clipboard_tool", Success = true, Output = Truncate(result, 3000), SummaryLine = op == "set" ? result : "已读取剪贴板内容" };
		}

		private static ToolExecutionResult ExecuteSystemInfo()
		{
			StringBuilder sb = new StringBuilder();
			sb.AppendFormat("主机名：{0} | 用户：{1} | CPU 逻辑核数：{2}\r\n", Environment.MachineName, Environment.UserName, Environment.ProcessorCount);
			sb.AppendFormat("操作系统：{0} ({1})\r\n", Environment.OSVersion, Environment.Is64BitOperatingSystem ? "64位" : "32位");
			try
			{
				List<string> ips = new List<string>();
				foreach (IPAddress ip in Dns.GetHostEntry(Dns.GetHostName()).AddressList)
				{
					if (ip.AddressFamily == AddressFamily.InterNetwork) ips.Add(ip.ToString());
				}
				if (ips.Count > 0) sb.AppendLine("局域网 IP：" + string.Join(", ", ips.ToArray()));
			}
			catch { }
			sb.AppendLine("磁盘空间：");
			foreach (DriveInfo d in DriveInfo.GetDrives())
			{
				if (d.IsReady)
				{
					sb.AppendFormat("  {0} ({1}, {2}) 可用 {3:N2} GB / 共 {4:N2} GB\r\n", d.Name, d.DriveType, d.DriveFormat, d.AvailableFreeSpace / 1073741824.0, d.TotalSize / 1073741824.0);
				}
			}
			string outStr = sb.ToString().Trim();
			return new ToolExecutionResult { ToolName = "system_info", Success = true, Output = outStr, SummaryLine = "已获取本机硬件、磁盘与网络信息" };
		}

		private static ToolExecutionResult ExecuteTodoNote(string appRoot, Dictionary<string, object> args)
		{
			string dir = Path.Combine(appRoot, "data", "notes");
			Directory.CreateDirectory(dir);
			string path = Path.Combine(dir, "todos.json");
			JavaScriptSerializer ser = new JavaScriptSerializer();
			List<Dictionary<string, object>> items = new List<Dictionary<string, object>>();
			if (File.Exists(path))
			{
				try
				{
					object[] arr = ser.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as object[];
					if (arr != null) foreach (object o in arr) { Dictionary<string, object> d = o as Dictionary<string, object>; if (d != null) items.Add(d); }
				}
				catch { }
			}

			string op = GetStr(args, "op").Trim().ToLowerInvariant();
			if (string.IsNullOrEmpty(op)) op = "list";
			if (op == "add")
			{
				string text = GetStr(args, "text").Trim();
				if (string.IsNullOrEmpty(text)) throw new InvalidOperationException("缺少待办内容 text。");
				int nextId = items.Count > 0 ? (items.Max(delegate(Dictionary<string, object> d) { return GetInt(d, "id", 0); }) + 1) : 1;
				Dictionary<string, object> n = new Dictionary<string, object>();
				n["id"] = nextId;
				n["text"] = text;
				n["done"] = false;
				n["created"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
				items.Add(n);
				File.WriteAllText(path, ser.Serialize(items), Encoding.UTF8);
				return new ToolExecutionResult { ToolName = "todo_note", Success = true, Output = string.Format("已添加待办 #{0}：{1}", nextId, text), SummaryLine = string.Format("新增待办 #{0}", nextId) };
			}
			if (op == "done" || op == "delete")
			{
				int id = GetInt(args, "id", 0);
				Dictionary<string, object> found = items.FirstOrDefault(delegate(Dictionary<string, object> d) { return GetInt(d, "id", 0) == id; });
				if (found == null) throw new InvalidOperationException("未找到编号为 #" + id + " 的待办。");
				if (op == "done") found["done"] = true; else items.Remove(found);
				File.WriteAllText(path, ser.Serialize(items), Encoding.UTF8);
				string msg = (op == "done") ? ("已完成待办 #" + id) : ("已删除待办 #" + id);
				return new ToolExecutionResult { ToolName = "todo_note", Success = true, Output = msg, SummaryLine = msg };
			}
			StringBuilder sb = new StringBuilder();
			if (items.Count == 0) sb.Append("当前暂无待办事项。");
			else
			{
				foreach (Dictionary<string, object> d in items)
				{
					bool isDone = GetBool(d, "done", false);
					sb.AppendFormat("#{0} [{1}] {2} ({3})\r\n", GetInt(d, "id", 0), isDone ? "✓" : " ", GetStr(d, "text"), GetStr(d, "created"));
				}
			}
			return new ToolExecutionResult { ToolName = "todo_note", Success = true, Output = sb.ToString().Trim(), SummaryLine = string.Format("共 {0} 条待办", items.Count) };
		}

		// =========================================================================
		// 目录、文件读取/搜索/写入、PDF、网页抓取、受限 Shell
		// =========================================================================

		private static ToolExecutionResult ExecuteListDir(Dictionary<string, object> args)
		{
			string dir = GetStr(args, "path");
			if (string.IsNullOrWhiteSpace(dir)) dir = Environment.CurrentDirectory;
			if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("目录不存在：" + dir);

			StringBuilder sb = new StringBuilder();
			int count = 0;
			foreach (string d in Directory.GetDirectories(dir))
			{
				if (count >= 80) break;
				sb.AppendLine("[DIR]  " + Path.GetFileName(d));
				count++;
			}
			foreach (string f in Directory.GetFiles(dir))
			{
				if (count >= 80) break;
				FileInfo fi = new FileInfo(f);
				sb.AppendFormat("[FILE] {0} ({1:N1} KB, {2:yyyy-MM-dd HH:mm})\r\n", fi.Name, fi.Length / 1024.0, fi.LastWriteTime);
				count++;
			}
			string outStr = sb.Length > 0 ? sb.ToString().Trim() : "(空目录)";
			return new ToolExecutionResult { ToolName = "list_dir", Success = true, Output = outStr, SummaryLine = string.Format("列出 `{0}` 共 {1} 项", dir, count) };
		}

		private static ToolExecutionResult ExecuteReadFile(Dictionary<string, object> args)
		{
			string path = GetStr(args, "path");
			if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new FileNotFoundException("文件不存在：" + path);
			string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
			if (ext == ".docx") return new ToolExecutionResult { ToolName = "read_file", Success = true, Output = Truncate(OfficeSuite.ReadDocxIndexed(path) ?? "", 3500), SummaryLine = "已读取 Word `" + Path.GetFileName(path) + "`" };
			if (ext == ".xlsx") return new ToolExecutionResult { ToolName = "read_file", Success = true, Output = Truncate(OfficeSuite.ReadXlsxAsMarkdown(path) ?? "", 3500), SummaryLine = "已读取 Excel `" + Path.GetFileName(path) + "`" };
			if (ext == ".pptx") return new ToolExecutionResult { ToolName = "read_file", Success = true, Output = Truncate(OfficeSuite.ReadPptxAsMarkdown(path) ?? "", 3500), SummaryLine = "已读取 PPT `" + Path.GetFileName(path) + "`" };
			string[] lines = File.ReadAllLines(path, Encoding.UTF8);
			int start = Math.Max(1, GetInt(args, "start_line", 1));
			int end = Math.Min(lines.Length, GetInt(args, "end_line", Math.Min(lines.Length, start + 99)));
			StringBuilder sb = new StringBuilder();
			for (int i = start; i <= end; i++) sb.AppendFormat("{0,4} | {1}\r\n", i, lines[i - 1]);
			return new ToolExecutionResult { ToolName = "read_file", Success = true, Output = sb.ToString().Trim(), SummaryLine = string.Format("读取 `{0}` 第 {1}~{2} 行（共 {3} 行）", Path.GetFileName(path), start, end, lines.Length) };
		}

		private static ToolExecutionResult ExecuteSearchFiles(Dictionary<string, object> args)
		{
			string dir = GetStr(args, "dir");
			if (string.IsNullOrWhiteSpace(dir)) dir = GetStr(args, "path");
			if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) throw new DirectoryNotFoundException("搜索目录不存在：" + dir);
			string pattern = GetStr(args, "pattern");
			if (string.IsNullOrWhiteSpace(pattern)) pattern = "*";
			string keyword = GetStr(args, "keyword");

			StringBuilder sb = new StringBuilder();
			int hits = 0;
			foreach (string file in Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories))
			{
				if (hits >= 40) break;
				if (file.IndexOf("\\.git\\", StringComparison.OrdinalIgnoreCase) >= 0 || file.IndexOf("\\node_modules\\", StringComparison.OrdinalIgnoreCase) >= 0 || file.IndexOf("\\__pycache__\\", StringComparison.OrdinalIgnoreCase) >= 0) continue;
				if (string.IsNullOrEmpty(keyword)) { sb.AppendLine(file); hits++; }
				else
				{
					try
					{
						if (new FileInfo(file).Length > 2 * 1024 * 1024) continue;
						string[] lines = File.ReadAllLines(file, Encoding.UTF8);
						for (int i = 0; i < lines.Length && hits < 40; i++)
						{
							if (lines[i].IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
							{
								sb.AppendFormat("{0}:{1}: {2}\r\n", file, i + 1, Truncate(lines[i].Trim(), 120));
								hits++;
							}
						}
					}
					catch { }
				}
			}
			return new ToolExecutionResult { ToolName = "search_files", Success = true, Output = hits > 0 ? sb.ToString().Trim() : "未找到匹配项。", SummaryLine = string.Format("在 `{0}` 命中 {1} 条结果", dir, hits) };
		}

		private static ToolExecutionResult ExecuteWriteFile(string appRoot, Dictionary<string, object> args)
		{
			string rawPath = GetStr(args, "path");
			string content = GetStr(args, "content");
			if (string.IsNullOrWhiteSpace(rawPath)) rawPath = "output.txt";
			string outPath = Path.IsPathRooted(rawPath) ? rawPath : Path.Combine(appRoot, "data", "workspace", rawPath.TrimStart('\\', '/'));
			string dir = Path.GetDirectoryName(outPath);
			if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
			CodeAgent.SaveCodeSnapshot(appRoot, outPath);
			File.WriteAllText(outPath, content ?? "", new UTF8Encoding(false));
			return new ToolExecutionResult { ToolName = "write_file", Success = true, Output = "已写入文件：" + outPath + "（" + (content ?? "").Length + " 字符）", SummaryLine = "已写入 `" + outPath + "`" };
		}

		private static ToolExecutionResult ExecutePdfTool(string appRoot, Dictionary<string, object> args)
		{
			string pyExe = CodeAgent.FindBundledPython(appRoot);
			if (string.IsNullOrEmpty(pyExe)) throw new InvalidOperationException("未找到内置 Python 运行时。");
			string exportDir = Path.Combine(appRoot, "data", "exports");
			Directory.CreateDirectory(exportDir);
			string argsJson = new JavaScriptSerializer().Serialize(args);
			string tmpPy = Path.Combine(Path.GetTempPath(), "aidesk_pdf_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".py");
			string pyCode = @"
import sys, os, json
args = json.loads(sys.argv[1])
export_dir = sys.argv[2]
op = str(args.get('op', 'info')).lower()
if op == 'info':
    inp = args.get('input', '')
    import pypdfium2 as pdfium
    doc = pdfium.PdfDocument(inp)
    print(f'PDF 文件: {os.path.basename(inp)} | 总页数: {len(doc)} 页 | 大小: {os.path.getsize(inp)/1024:.1f} KB')
elif op == 'images_to_pdf':
    from PIL import Image
    imgs = args.get('inputs', [])
    out = args.get('output') or os.path.join(export_dir, 'merged_images.pdf')
    if not os.path.isabs(out): out = os.path.join(export_dir, out)
    opened = [Image.open(p).convert('RGB') for p in imgs if os.path.exists(p)]
    if not opened: raise RuntimeError('没有找到有效的图片文件')
    opened[0].save(out, save_all=True, append_images=opened[1:])
    print(f'已将 {len(opened)} 张图片合成为 PDF: {out}')
elif op == 'merge':
    from pypdf import PdfWriter
    inputs = args.get('inputs', [])
    out = args.get('output') or os.path.join(export_dir, 'merged.pdf')
    if not os.path.isabs(out): out = os.path.join(export_dir, out)
    w = PdfWriter()
    for p in inputs:
        if os.path.exists(p): w.append(p)
    with open(out, 'wb') as f: w.write(f)
    print(f'已合并 {len(inputs)} 个 PDF 到: {out}')
elif op == 'split':
    from pypdf import PdfReader, PdfWriter
    inp = args.get('input', '')
    start_p = max(1, int(args.get('start_page', 1)))
    end_p = int(args.get('end_page', start_p))
    out = args.get('output') or os.path.join(export_dir, f'split_{start_p}_{end_p}.pdf')
    if not os.path.isabs(out): out = os.path.join(export_dir, out)
    r = PdfReader(inp)
    w = PdfWriter()
    for idx in range(start_p - 1, min(len(r.pages), end_p)):
        w.add_page(r.pages[idx])
    with open(out, 'wb') as f: w.write(f)
    print(f'已提取第 {start_p}-{end_p} 页到: {out}')
else:
    raise RuntimeError('不支持的 pdf_tool 操作: ' + op)
";
			try
			{
				File.WriteAllText(tmpPy, pyCode, new UTF8Encoding(false));
				string outStr = RunBundledPython(pyExe, new string[] { tmpPy, argsJson, exportDir }, 15000);
				return new ToolExecutionResult { ToolName = "pdf_tool", Success = true, Output = outStr, SummaryLine = outStr };
			}
			finally { try { if (File.Exists(tmpPy)) File.Delete(tmpPy); } catch { } }
		}

		private static ToolExecutionResult ExecuteWebFetch(Dictionary<string, object> args)
		{
			string url = GetStr(args, "url").Trim();
			if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("web_fetch 仅支持 http/https 网址。");
			using (Process p = new Process())
			{
				p.StartInfo = new ProcessStartInfo { FileName = "curl.exe", Arguments = "-fsSL --connect-timeout 8 --max-time 15 -A \"Mozilla/5.0 AiDesk/2.3\" \"" + url + "\"", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
				p.Start();
				string html = p.StandardOutput.ReadToEnd();
				if (!p.WaitForExit(16000) || p.ExitCode != 0 || string.IsNullOrWhiteSpace(html))
					throw new InvalidOperationException("无法抓取网页（当前可能处于离线模式或目标网站拒绝访问）。");
				string cleaned = Regex.Replace(html, @"<(script|style|noscript)[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
				cleaned = Regex.Replace(cleaned, @"<[^>]+>", " ");
				cleaned = Truncate(Regex.Replace(cleaned, @"\s+", " ").Trim(), 3600);
				return new ToolExecutionResult { ToolName = "web_fetch", Success = true, Output = cleaned, SummaryLine = string.Format("已抓取 `{0}`（提取 {1} 字）", url, cleaned.Length) };
			}
		}

		private static ToolExecutionResult ExecuteRunShell(Dictionary<string, object> args, Func<string, bool> confirmShellCallback)
		{
			string cmd = GetStr(args, "command").Trim();
			if (string.IsNullOrWhiteSpace(cmd)) throw new InvalidOperationException("run_shell 缺少 command 参数。");
			string firstToken = cmd.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];
			bool hasChain = cmd.IndexOf('&') >= 0 || cmd.IndexOf('|') >= 0 || cmd.IndexOf('>') >= 0 || cmd.IndexOf('<') >= 0 || cmd.IndexOf(';') >= 0;
			bool isSafeReadOnly = !hasChain && SafeReadOnlyCommands.Contains(firstToken);
			if (!isSafeReadOnly)
			{
				bool approved = (confirmShellCallback != null) && confirmShellCallback(cmd);
				if (!approved)
					return new ToolExecutionResult { ToolName = "run_shell", Success = false, Output = "用户拒绝或未授权执行非只读系统命令：" + cmd, SummaryLine = "已拦截未授权命令 `" + Truncate(cmd, 60) + "`" };
			}
			using (ProcessJob job = new ProcessJob())
			using (Process p = new Process())
			{
				p.StartInfo = new ProcessStartInfo { FileName = "cmd.exe", Arguments = "/c " + cmd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
				p.Start();
				job.Assign(p);
				string stdout = p.StandardOutput.ReadToEnd();
				string stderr = p.StandardError.ReadToEnd();
				if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } throw new TimeoutException("命令执行超过 10 秒已自动终止。"); }
				string combined = (stdout + "\r\n" + stderr).Trim();
				return new ToolExecutionResult { ToolName = "run_shell", Success = (p.ExitCode == 0), Output = string.IsNullOrWhiteSpace(combined) ? "(命令已执行，无输出)" : Truncate(combined, 3000), SummaryLine = string.Format("执行 `{0}` (ExitCode={1})", Truncate(cmd, 50), p.ExitCode) };
			}
		}

		private static string RunBundledPython(string pyExe, string[] argv, int timeoutMs)
		{
			StringBuilder argLine = new StringBuilder("-I -B");
			foreach (string a in argv) argLine.Append(" \"").Append((a ?? "").Replace("\"", "\\\"")).Append('"');
			using (ProcessJob job = new ProcessJob())
			using (Process p = new Process())
			{
				p.StartInfo = new ProcessStartInfo { FileName = pyExe, Arguments = argLine.ToString(), UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
				p.StartInfo.EnvironmentVariables["PYTHONDONTWRITEBYTECODE"] = "1";
				p.StartInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
				p.Start();
				job.Assign(p);
				string stdout = p.StandardOutput.ReadToEnd();
				string stderr = p.StandardError.ReadToEnd();
				if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } throw new TimeoutException("Python 工具执行超时。"); }
				if (p.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr.Trim());
				return stdout.Trim();
			}
		}

		private static string[] SplitCsvLine(string line)
		{
			List<string> cols = new List<string>();
			StringBuilder cur = new StringBuilder();
			bool inQuotes = false;
			for (int i = 0; i < line.Length; i++)
			{
				char ch = line[i];
				if (ch == '"')
				{
					if (inQuotes && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
					else inQuotes = !inQuotes;
				}
				else if (ch == ',' && !inQuotes) { cols.Add(cur.ToString().Trim()); cur.Length = 0; }
				else cur.Append(ch);
			}
			cols.Add(cur.ToString().Trim());
			return cols.ToArray();
		}

		private static string PrettyFormatJson(string raw)
		{
			StringBuilder sb = new StringBuilder();
			int indent = 0;
			bool inString = false;
			for (int i = 0; i < raw.Length; i++)
			{
				char ch = raw[i];
				if (ch == '"' && (i == 0 || raw[i - 1] != '\\')) inString = !inString;
				if (!inString)
				{
					if (ch == '{' || ch == '[') { sb.Append(ch).AppendLine().Append(' ', ++indent * 2); continue; }
					if (ch == '}' || ch == ']') { sb.AppendLine().Append(' ', Math.Max(0, --indent) * 2).Append(ch); continue; }
					if (ch == ',') { sb.Append(ch).AppendLine().Append(' ', indent * 2); continue; }
					if (ch == ':') { sb.Append(": "); continue; }
				}
				sb.Append(ch);
			}
			return sb.ToString();
		}

		private static string GetStr(Dictionary<string, object> obj, string key)
		{
			object v;
			return (obj != null && obj.TryGetValue(key, out v) && v != null) ? Convert.ToString(v) : "";
		}

		private static int GetInt(Dictionary<string, object> obj, string key, int fallback)
		{
			object v;
			if (obj != null && obj.TryGetValue(key, out v) && v != null) { int n; if (int.TryParse(Convert.ToString(v), out n)) return n; }
			return fallback;
		}

		private static bool GetBool(Dictionary<string, object> obj, string key, bool fallback)
		{
			object v;
			if (obj != null && obj.TryGetValue(key, out v) && v != null) { if (v is bool) return (bool)v; bool b; if (bool.TryParse(Convert.ToString(v), out b)) return b; }
			return fallback;
		}

		private static string Truncate(string s, int max)
		{
			if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
			return s.Substring(0, max) + "...";
		}

		private sealed class SafeMathEvaluator
		{
			private readonly string text;
			private int pos;
			private SafeMathEvaluator(string expr) { text = (expr ?? "").Replace(" ", "").Replace("\t", ""); pos = 0; }
			public static double Evaluate(string expr)
			{
				if (string.IsNullOrWhiteSpace(expr)) throw new InvalidOperationException("数学表达式为空。");
				SafeMathEvaluator ev = new SafeMathEvaluator(expr);
				double val = ev.ParseExpression();
				if (ev.pos < ev.text.Length) throw new InvalidOperationException("表达式存在无法解析的字符：" + ev.text.Substring(ev.pos));
				return val;
			}
			private double ParseExpression() { double x = ParseTerm(); while (pos < text.Length) { if (text[pos] == '+') { pos++; x += ParseTerm(); } else if (text[pos] == '-') { pos++; x -= ParseTerm(); } else break; } return x; }
			private double ParseTerm() { double x = ParsePower(); while (pos < text.Length) { if (text[pos] == '*') { pos++; x *= ParsePower(); } else if (text[pos] == '/') { pos++; double d = ParsePower(); if (Math.Abs(d) < 1e-15) throw new DivideByZeroException("除数不能为 0。"); x /= d; } else if (text[pos] == '%') { pos++; x %= ParsePower(); } else break; } return x; }
			private double ParsePower() { double x = ParseUnary(); if (pos < text.Length && text[pos] == '^') { pos++; x = Math.Pow(x, ParsePower()); } return x; }
			private double ParseUnary() { if (pos < text.Length && text[pos] == '+') { pos++; return ParseUnary(); } if (pos < text.Length && text[pos] == '-') { pos++; return -ParseUnary(); } return ParsePrimary(); }
			private double ParsePrimary()
			{
				if (pos >= text.Length) throw new InvalidOperationException("表达式不完整。");
				if (text[pos] == '(') { pos++; double v = ParseExpression(); if (pos >= text.Length || text[pos] != ')') throw new InvalidOperationException("缺少右括号。"); pos++; return v; }
				if (char.IsLetter(text[pos]))
				{
					int start = pos;
					while (pos < text.Length && char.IsLetterOrDigit(text[pos])) pos++;
					string name = text.Substring(start, pos - start).ToLowerInvariant();
					if (name == "pi") return Math.PI;
					if (name == "e") return Math.E;
					if (pos >= text.Length || text[pos] != '(') throw new InvalidOperationException("未知标识符：" + name);
					pos++;
					List<double> fnArgs = new List<double>();
					fnArgs.Add(ParseExpression());
					while (pos < text.Length && text[pos] == ',') { pos++; fnArgs.Add(ParseExpression()); }
					if (pos >= text.Length || text[pos] != ')') throw new InvalidOperationException("函数缺少右括号：" + name);
					pos++;
					switch (name)
					{
						case "sqrt": return Math.Sqrt(fnArgs[0]);
						case "abs": return Math.Abs(fnArgs[0]);
						case "sin": return Math.Sin(fnArgs[0]);
						case "cos": return Math.Cos(fnArgs[0]);
						case "tan": return Math.Tan(fnArgs[0]);
						case "log": return fnArgs.Count > 1 ? Math.Log(fnArgs[0], fnArgs[1]) : Math.Log10(fnArgs[0]);
						case "ln": return Math.Log(fnArgs[0]);
						case "round": return Math.Round(fnArgs[0]);
						case "pow": return Math.Pow(fnArgs[0], fnArgs.Count > 1 ? fnArgs[1] : 2.0);
						case "min": return fnArgs.Count > 1 ? Math.Min(fnArgs[0], fnArgs[1]) : fnArgs[0];
						case "max": return fnArgs.Count > 1 ? Math.Max(fnArgs[0], fnArgs[1]) : fnArgs[0];
						default: throw new InvalidOperationException("不支持的数学函数：" + name);
					}
				}
				int numStart = pos;
				while (pos < text.Length && (char.IsDigit(text[pos]) || text[pos] == '.')) pos++;
				double num;
				if (!double.TryParse(text.Substring(numStart, pos - numStart), NumberStyles.Float, CultureInfo.InvariantCulture, out num)) throw new InvalidOperationException("无效数字：" + text.Substring(numStart));
				return num;
			}
		}
	}
}
