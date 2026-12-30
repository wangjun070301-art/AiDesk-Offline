using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AiDesk
{
	internal sealed class CustomCodeGenResult
	{
		public bool Success;
		public string Title;
		public string SourceCode;
		public string Diagnostics;
		public string Error;
		public int CompileAttempts;
	}

	/// <summary>
	/// 窗体规格严格解析、增量修改、版本撤销、项目存取与可读 C# 源码生成器（v4.7.0）。
	/// </summary>
	internal sealed class FormProject
	{
		internal const int MaxSpecBytes = 32 * 1024;
		internal const int MaxProjectFileBytes = 128 * 1024;
		internal const int MaxJsonDepth = 8;
		internal const int MaxControls = 40;
		internal const int MaxActions = 32;
		internal const int MaxUndoSteps = 10;
		internal const string RuntimeResourceName = "AiDesk.Templates.FormRuntime.cs";

		private static readonly Regex ValidIdRegex = new Regex(@"^[A-Za-z][A-Za-z0-9_]{0,31}$", RegexOptions.Compiled);
		private static readonly HashSet<string> AllowedLayouts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "stack", "split", "tabs" };
		private static readonly HashSet<string> AllowedThemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "system", "light", "dark" };
		private static readonly HashSet<string> AllowedControlKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"numberlabel", "label", "button", "text", "number", "choice", "check", "grid", "bar"
		};
		private static readonly HashSet<string> AllowedColumnKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"text", "number", "average"
		};
		private static readonly HashSet<string> AllowedOps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"increment", "decrement", "clearpair", "addrow", "deleteselectedrow", "filtergrid", "clearfilter",
			"sortgrid", "calcexpr", "exporttable", "hostaction", "timerstart", "timerstop", "timerreset"
		};

		private sealed class UndoSnapshot
		{
			public FormSpec Spec;
			public bool IsCustomCodeMode;
			public string CustomCSharpSource;
			public string CustomTitle;
			public string Summary;
		}

		public string ProjectId { get; set; }
		public long Revision { get; set; }
		public FormSpec Spec { get; set; }
		public FormState State { get; set; }
		public bool IsCustomCodeMode { get; set; }
		public string CustomCSharpSource { get; set; }
		public string CustomTitle { get; set; }
		public string SourceFilePath { get; set; }
		public bool IsDirty { get; set; }

		private readonly List<UndoSnapshot> undoStack = new List<UndoSnapshot>();

		public FormProject()
		{
			ProjectId = "proj_" + Guid.NewGuid().ToString("N").Substring(0, 10);
			Revision = 1;
			Spec = CreateCounterTemplate();
			State = FormState.CreateInitial(Spec);
		}

		public int UndoCount { get { return undoStack.Count; } }

		public void CommitNewSpec(FormSpec nextSpec, string changeSummary, bool preserveState)
		{
			if (nextSpec == null) throw new ArgumentNullException("nextSpec");
			PushUndoSnapshot(changeSummary ?? "修改设计");
			IsCustomCodeMode = false;
			Spec = nextSpec.Clone();
			if (preserveState && State != null)
			{
				State.MigrateToSpec(Spec);
			}
			else
			{
				State = FormState.CreateInitial(Spec);
			}
			Revision++;
			IsDirty = true;
		}

		public void CommitCustomCSharpSource(string title, string csharpSource, string changeSummary)
		{
			if (string.IsNullOrWhiteSpace(csharpSource)) throw new ArgumentException("源码不能为空");
			PushUndoSnapshot(changeSummary ?? "生成自定义 C# 界面源码");
			IsCustomCodeMode = true;
			CustomTitle = string.IsNullOrWhiteSpace(title) ? "自定义图形工具" : title.Trim();
			CustomCSharpSource = csharpSource;
			Revision++;
			IsDirty = true;
		}

		private void PushUndoSnapshot(string summary)
		{
			undoStack.Add(new UndoSnapshot
			{
				Spec = Spec != null ? Spec.Clone() : null,
				IsCustomCodeMode = IsCustomCodeMode,
				CustomCSharpSource = CustomCSharpSource ?? "",
				CustomTitle = CustomTitle ?? "",
				Summary = summary ?? "修改"
			});
			while (undoStack.Count > MaxUndoSteps)
			{
				undoStack.RemoveAt(0);
			}
		}

		public bool TryUndoDesign(out string error)
		{
			error = "";
			if (undoStack.Count == 0)
			{
				error = "没有可撤销的设计修改";
				return false;
			}
			UndoSnapshot snap = undoStack[undoStack.Count - 1];
			undoStack.RemoveAt(undoStack.Count - 1);
			IsCustomCodeMode = snap.IsCustomCodeMode;
			CustomCSharpSource = snap.CustomCSharpSource;
			CustomTitle = snap.CustomTitle;
			if (snap.Spec != null)
			{
				Spec = snap.Spec.Clone();
				if (State == null) State = FormState.CreateInitial(Spec);
				else State.MigrateToSpec(Spec);
			}
			Revision++; // 分配新修订号，杜绝过期异步回复再次生效
			IsDirty = true;
			return true;
		}

		// ================== 零依赖严格 JSON 解析器（原生拒绝重复键、超深、超长） ==================
		private sealed class StrictJsonParser
		{
			private readonly string text;
			private int pos;

			public StrictJsonParser(string json)
			{
				text = json ?? "";
				pos = 0;
			}

			public static bool TryParseObject(string raw, int maxBytes, int maxDepth, out Dictionary<string, object> obj, out string error)
			{
				obj = null;
				error = "";
				if (string.IsNullOrWhiteSpace(raw))
				{
					error = "ERR_EMPTY_JSON: JSON 内容为空";
					return false;
				}
				if (raw.IndexOf("<tool_call>", StringComparison.OrdinalIgnoreCase) >= 0 ||
					raw.IndexOf("<code_action>", StringComparison.OrdinalIgnoreCase) >= 0 ||
					raw.IndexOf("<office_action>", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					error = "ERR_FORBIDDEN_TAG: 输出包含禁止的动作标签，已拒绝";
					return false;
				}
				string candidate;
				if (!TryExtractSingleJsonObject(raw, out candidate, out error))
				{
					return false;
				}
				if (Encoding.UTF8.GetByteCount(candidate) > maxBytes)
				{
					error = string.Format("ERR_SIZE_LIMIT: JSON 超过上限 {0} 字节", maxBytes);
					return false;
				}
				StrictJsonParser p = new StrictJsonParser(candidate);
				try
				{
					p.SkipWs();
					object root = p.ParseValue(1, maxDepth);
					p.SkipWs();
					if (p.pos != p.text.Length)
					{
						error = "ERR_TRAILING_CONTENT: JSON 末尾存在多余内容或第二个对象";
						return false;
					}
					obj = root as Dictionary<string, object>;
					if (obj == null)
					{
						error = "ERR_ROOT_NOT_OBJECT: 根节点必须是 JSON 对象";
						return false;
					}
					return true;
				}
				catch (Exception ex)
				{
					error = ex.Message;
					return false;
				}
			}

			private static bool TryExtractSingleJsonObject(string raw, out string extracted, out string error)
			{
				extracted = "";
				error = "";
				string trimmed = raw.Trim();
				// 允许提取回复中唯一一个 ```json ... ``` 围栏（适配 4B 模型习惯）
				MatchCollection fences = Regex.Matches(trimmed, @"```(?:json)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase);
				if (fences.Count > 1)
				{
					error = "ERR_MULTIPLE_BLOCKS: 检测到多个代码块，请仅输出一个 JSON 对象";
					return false;
				}
				if (fences.Count == 1)
				{
					extracted = fences[0].Groups[1].Value.Trim();
					return true;
				}
				if (trimmed.StartsWith("{"))
				{
					extracted = trimmed;
					return true;
				}
				int firstBrace = trimmed.IndexOf('{');
				int lastBrace = trimmed.LastIndexOf('}');
				if (firstBrace >= 0 && lastBrace > firstBrace)
				{
					extracted = trimmed.Substring(firstBrace, lastBrace - firstBrace + 1).Trim();
					return true;
				}
				error = "ERR_NO_JSON_OBJECT: 未找到有效的 JSON 对象";
				return false;
			}

			private void SkipWs()
			{
				while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
			}

			private object ParseValue(int depth, int maxDepth)
			{
				if (depth > maxDepth) throw new InvalidOperationException("ERR_MAX_DEPTH: JSON 嵌套超过上限 " + maxDepth);
				SkipWs();
				if (pos >= text.Length) throw new InvalidOperationException("ERR_UNEXPECTED_EOF: JSON 意外截断");
				char ch = text[pos];
				if (ch == '{') return ParseObject(depth, maxDepth);
				if (ch == '[') return ParseArray(depth, maxDepth);
				if (ch == '"') return ParseString();
				if (ch == 't' && text.Length - pos >= 4 && text.Substring(pos, 4) == "true") { pos += 4; return true; }
				if (ch == 'f' && text.Length - pos >= 5 && text.Substring(pos, 5) == "false") { pos += 5; return false; }
				if (ch == 'n' && text.Length - pos >= 4 && text.Substring(pos, 4) == "null") { pos += 4; return null; }
				if (ch == '-' || (ch >= '0' && ch <= '9')) return ParseNumber();
				throw new InvalidOperationException("ERR_SYNTAX: 位置 " + pos + " 存在非法字符 '" + ch + "'");
			}

			private Dictionary<string, object> ParseObject(int depth, int maxDepth)
			{
				pos++; // '{'
				Dictionary<string, object> dict = new Dictionary<string, object>(StringComparer.Ordinal);
				HashSet<string> seenFolded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				SkipWs();
				if (pos < text.Length && text[pos] == '}') { pos++; return dict; }
				while (true)
				{
					SkipWs();
					if (pos >= text.Length || text[pos] != '"')
						throw new InvalidOperationException("ERR_EXPECT_KEY: 位置 " + pos + " 缺少属性名");
					string key = ParseString();
					if (!seenFolded.Add(key))
						throw new InvalidOperationException("ERR_DUPLICATE_KEY: 存在重复属性名 '" + key + "'");
					SkipWs();
					if (pos >= text.Length || text[pos] != ':')
						throw new InvalidOperationException("ERR_EXPECT_COLON: 属性 '" + key + "' 缺少冒号");
					pos++;
					object val = ParseValue(depth + 1, maxDepth);
					dict[key] = val;
					SkipWs();
					if (pos >= text.Length) throw new InvalidOperationException("ERR_UNCLOSED_OBJECT: 对象未闭合");
					if (text[pos] == '}') { pos++; return dict; }
					if (text[pos] != ',') throw new InvalidOperationException("ERR_EXPECT_COMMA: 位置 " + pos + " 缺少逗号");
					pos++;
				}
			}

			private List<object> ParseArray(int depth, int maxDepth)
			{
				pos++; // '['
				List<object> list = new List<object>();
				SkipWs();
				if (pos < text.Length && text[pos] == ']') { pos++; return list; }
				while (true)
				{
					list.Add(ParseValue(depth + 1, maxDepth));
					SkipWs();
					if (pos >= text.Length) throw new InvalidOperationException("ERR_UNCLOSED_ARRAY: 数组未闭合");
					if (text[pos] == ']') { pos++; return list; }
					if (text[pos] != ',') throw new InvalidOperationException("ERR_EXPECT_COMMA: 数组元素间缺少逗号");
					pos++;
				}
			}

			private string ParseString()
			{
				pos++; // '"'
				StringBuilder sb = new StringBuilder();
				while (pos < text.Length)
				{
					char ch = text[pos++];
					if (ch == '"') return sb.ToString();
					if (ch == '\\')
					{
						if (pos >= text.Length) throw new InvalidOperationException("ERR_ESCAPE_EOF: 转义字符未完成");
						char esc = text[pos++];
						switch (esc)
						{
						case '"': sb.Append('"'); break;
						case '\\': sb.Append('\\'); break;
						case '/': sb.Append('/'); break;
						case 'b': sb.Append('\b'); break;
						case 'f': sb.Append('\f'); break;
						case 'n': sb.Append('\n'); break;
						case 'r': sb.Append('\r'); break;
						case 't': sb.Append('\t'); break;
						case 'u':
							if (pos + 4 > text.Length) throw new InvalidOperationException("ERR_UNICODE_ESC: 无效 Unicode 转义");
							int code;
							if (!int.TryParse(text.Substring(pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
								throw new InvalidOperationException("ERR_UNICODE_ESC: 无效十六进制转义");
							sb.Append((char)code);
							pos += 4;
							break;
						default:
							throw new InvalidOperationException("ERR_BAD_ESCAPE: 不支持的转义 \\" + esc);
						}
					}
					else
					{
						sb.Append(ch);
					}
				}
				throw new InvalidOperationException("ERR_UNCLOSED_STRING: 字符串未闭合");
			}

			private decimal ParseNumber()
			{
				int start = pos;
				if (text[pos] == '-') pos++;
				while (pos < text.Length && char.IsDigit(text[pos])) pos++;
				if (pos < text.Length && text[pos] == '.')
				{
					pos++;
					while (pos < text.Length && char.IsDigit(text[pos])) pos++;
				}
				if (pos < text.Length && (text[pos] == 'e' || text[pos] == 'E'))
				{
					pos++;
					if (pos < text.Length && (text[pos] == '+' || text[pos] == '-')) pos++;
					while (pos < text.Length && char.IsDigit(text[pos])) pos++;
				}
				string slice = text.Substring(start, pos - start);
				decimal d;
				if (!decimal.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
					throw new InvalidOperationException("ERR_BAD_NUMBER: 无效数字 " + slice);
				return d;
			}
		}

		// ================== 规格解析与校验 ==================
		private static bool CheckAllowedKeys(Dictionary<string, object> dict, string context, string[] allowed, out string error)
		{
			error = "";
			HashSet<string> set = new HashSet<string>(allowed, StringComparer.Ordinal);
			foreach (string k in dict.Keys)
			{
				if (!set.Contains(k))
				{
					error = string.Format("ERR_UNKNOWN_FIELD: {0} 包含未允许的属性 '{1}'", context, k);
					return false;
				}
			}
			return true;
		}

		private static bool TryGetString(Dictionary<string, object> dict, string key, bool required, out string value, out string error)
		{
			value = "";
			error = "";
			object raw;
			if (!dict.TryGetValue(key, out raw) || raw == null)
			{
				if (required) { error = "ERR_MISSING_FIELD: 缺少必填字段 '" + key + "'"; return false; }
				return true;
			}
			string s = raw as string;
			if (s == null) { error = "ERR_TYPE_STRING: 字段 '" + key + "' 必须是字符串"; return false; }
			value = s;
			return true;
		}

		private static bool TryGetScalarAsString(Dictionary<string, object> dict, string key, out string value, out string error)
		{
			value = "";
			error = "";
			object raw;
			if (!dict.TryGetValue(key, out raw) || raw == null) return true;
			if (raw is string) { value = (string)raw; return true; }
			if (raw is decimal) { value = ((decimal)raw).ToString(CultureInfo.InvariantCulture); return true; }
			if (raw is bool) { value = ((bool)raw) ? "true" : "false"; return true; }
			error = "ERR_TYPE_SCALAR: 字段 '" + key + "' 必须是字符串或数字";
			return false;
		}

		private static bool TryGetOptionalRefString(Dictionary<string, object> dict, string key, out string value, out string error)
		{
			value = "";
			error = "";
			object raw;
			if (!dict.TryGetValue(key, out raw) || raw == null) return true;
			if (raw is string) { value = (string)raw; return true; }
			// 兼容小模型对无引用字段输出 false/null 的习惯
			if (raw is bool && !(bool)raw) { value = ""; return true; }
			error = "ERR_TYPE_STRING: 字段 '" + key + "' 必须是控件 ID 字符串";
			return false;
		}

		private static bool TryGetDecimal(Dictionary<string, object> dict, string key, out bool present, out decimal value, out string error)
		{
			present = false;
			value = 0m;
			error = "";
			object raw;
			if (!dict.TryGetValue(key, out raw) || raw == null) return true;
			if (raw is decimal)
			{
				present = true;
				value = (decimal)raw;
				return true;
			}
			error = "ERR_TYPE_NUMBER: 字段 '" + key + "' 必须是数字";
			return false;
		}

		internal static bool TryReadSpec(string text, out FormSpec spec, out string error)
		{
			spec = null;
			Dictionary<string, object> root;
			if (!StrictJsonParser.TryParseObject(text, MaxSpecBytes, MaxJsonDepth, out root, out error))
			{
				return false;
			}
			return TryReadSpecFromDict(root, out spec, out error);
		}

		private static bool TryReadSpecFromDict(Dictionary<string, object> root, out FormSpec spec, out string error)
		{
			spec = null;
			if (!CheckAllowedKeys(root, "FormSpec", new string[] { "v", "title", "layout", "theme", "controls", "actions" }, out error))
			{
				return false;
			}
			bool hasV;
			decimal vNum;
			if (!TryGetDecimal(root, "v", out hasV, out vNum, out error) || !hasV || vNum != 1m)
			{
				error = string.IsNullOrEmpty(error) ? "ERR_VERSION: 字段 'v' 必须为 1" : error;
				return false;
			}
			string title, layout, theme;
			if (!TryGetString(root, "title", true, out title, out error)) return false;
			if (!TryGetString(root, "layout", false, out layout, out error)) return false;
			if (!TryGetString(root, "theme", false, out theme, out error)) return false;

			FormSpec s = new FormSpec
			{
				Version = 1,
				Title = title.Trim(),
				Layout = string.IsNullOrWhiteSpace(layout) ? "stack" : layout.Trim().ToLowerInvariant(),
				Theme = string.IsNullOrWhiteSpace(theme) ? "light" : theme.Trim().ToLowerInvariant()
			};

			object rawControls;
			if (!root.TryGetValue("controls", out rawControls) || !(rawControls is List<object>))
			{
				error = "ERR_MISSING_CONTROLS: 缺少 controls 数组";
				return false;
			}
			List<object> ctrlList = (List<object>)rawControls;
			for (int i = 0; i < ctrlList.Count; i++)
			{
				Dictionary<string, object> cd = ctrlList[i] as Dictionary<string, object>;
				if (cd == null) { error = "ERR_CONTROL_TYPE: controls[" + i + "] 必须是对象"; return false; }
				ControlSpec cs;
				if (!TryReadControl(cd, i, out cs, out error)) return false;
				s.Controls.Add(cs);
			}

			object rawActions;
			if (root.TryGetValue("actions", out rawActions) && rawActions != null)
			{
				List<object> actList = rawActions as List<object>;
				if (actList == null) { error = "ERR_ACTIONS_TYPE: actions 必须是数组"; return false; }
				for (int i = 0; i < actList.Count; i++)
				{
					Dictionary<string, object> ad = actList[i] as Dictionary<string, object>;
					if (ad == null) { error = "ERR_ACTION_TYPE: actions[" + i + "] 必须是对象"; return false; }
					ActionSpec act;
					if (!TryReadAction(ad, i, out act, out error)) return false;
					s.Actions.Add(act);
				}
			}

			if (!ValidateSpec(s, out error)) return false;
			spec = s;
			return true;
		}

		private static bool TryReadControl(Dictionary<string, object> cd, int idx, out ControlSpec cs, out string error)
		{
			cs = null;
			if (!CheckAllowedKeys(cd, "controls[" + idx + "]", new string[]
			{
				"id", "kind", "text", "placeholder", "defaultValue", "page", "min", "max", "decimals", "options", "columns", "dataSourceId", "labelColumn", "valueColumn"
			}, out error)) return false;

			string id, kind, text, ph, defVal, page, dsId, lblCol, valCol;
			if (!TryGetString(cd, "id", true, out id, out error)) return false;
			if (!TryGetString(cd, "kind", true, out kind, out error)) return false;
			if (!TryGetString(cd, "text", false, out text, out error)) return false;
			if (!TryGetString(cd, "placeholder", false, out ph, out error)) return false;
			if (!TryGetScalarAsString(cd, "defaultValue", out defVal, out error)) return false;
			if (!TryGetString(cd, "page", false, out page, out error)) return false;
			if (!TryGetString(cd, "dataSourceId", false, out dsId, out error)) return false;
			if (!TryGetString(cd, "labelColumn", false, out lblCol, out error)) return false;
			if (!TryGetString(cd, "valueColumn", false, out valCol, out error)) return false;

			bool hasMin, hasMax, hasDec;
			decimal minV, maxV, decV;
			if (!TryGetDecimal(cd, "min", out hasMin, out minV, out error)) return false;
			if (!TryGetDecimal(cd, "max", out hasMax, out maxV, out error)) return false;
			if (!TryGetDecimal(cd, "decimals", out hasDec, out decV, out error)) return false;

			cs = new ControlSpec
			{
				Id = id.Trim(),
				Kind = kind.Trim(),
				Text = text,
				Placeholder = ph,
				DefaultValue = defVal,
				Page = page,
				HasMin = hasMin,
				MinValue = minV,
				HasMax = hasMax,
				MaxValue = maxV,
				Decimals = hasDec ? (int)decV : 0,
				DataSourceId = dsId,
				LabelColumn = lblCol,
				ValueColumn = valCol
			};

			object rawOpts;
			if (cd.TryGetValue("options", out rawOpts) && rawOpts != null)
			{
				List<object> ol = rawOpts as List<object>;
				if (ol == null) { error = "ERR_OPTIONS_TYPE: options 必须是字符串数组"; return false; }
				for (int i = 0; i < ol.Count; i++)
				{
					string opt = ol[i] as string;
					if (opt == null) { error = "ERR_OPTION_ITEM: options 元素必须是字符串"; return false; }
					cs.Options.Add(opt);
				}
			}

			object rawCols;
			if (cd.TryGetValue("columns", out rawCols) && rawCols != null)
			{
				List<object> cl = rawCols as List<object>;
				if (cl == null) { error = "ERR_COLUMNS_TYPE: columns 必须是数组"; return false; }
				for (int i = 0; i < cl.Count; i++)
				{
					Dictionary<string, object> colDict = cl[i] as Dictionary<string, object>;
					if (colDict == null) { error = "ERR_COLUMN_ITEM: column 必须是对象"; return false; }
					ColumnSpec col;
					if (!TryReadColumn(colDict, out col, out error)) return false;
					cs.Columns.Add(col);
				}
			}
			return true;
		}

		private static bool TryReadColumn(Dictionary<string, object> colDict, out ColumnSpec col, out string error)
		{
			col = null;
			if (!CheckAllowedKeys(colDict, "column", new string[] { "id", "text", "kind", "min", "max", "decimals", "sourceColumns" }, out error))
				return false;
			string id, text, kind;
			if (!TryGetString(colDict, "id", true, out id, out error)) return false;
			if (!TryGetString(colDict, "text", true, out text, out error)) return false;
			if (!TryGetString(colDict, "kind", false, out kind, out error)) return false;
			bool hasMin, hasMax, hasDec;
			decimal minV, maxV, decV;
			if (!TryGetDecimal(colDict, "min", out hasMin, out minV, out error)) return false;
			if (!TryGetDecimal(colDict, "max", out hasMax, out maxV, out error)) return false;
			if (!TryGetDecimal(colDict, "decimals", out hasDec, out decV, out error)) return false;
			col = new ColumnSpec
			{
				Id = id.Trim(),
				Text = text,
				Kind = string.IsNullOrWhiteSpace(kind) ? "text" : kind.Trim().ToLowerInvariant(),
				HasMin = hasMin,
				MinValue = minV,
				HasMax = hasMax,
				MaxValue = maxV,
				Decimals = hasDec ? (int)decV : 1
			};
			object rawSrc;
			if (colDict.TryGetValue("sourceColumns", out rawSrc) && rawSrc != null)
			{
				List<object> sl = rawSrc as List<object>;
				if (sl == null) { error = "ERR_SRC_COLS: sourceColumns 必须是字符串数组"; return false; }
				for (int i = 0; i < sl.Count; i++)
				{
					string sc = sl[i] as string;
					if (sc == null) { error = "ERR_SRC_COL_ITEM: sourceColumns 元素必须是字符串"; return false; }
					col.SourceColumns.Add(sc.Trim());
				}
			}
			return true;
		}

		private static bool TryReadAction(Dictionary<string, object> ad, int idx, out ActionSpec act, out string error)
		{
			act = null;
			if (!CheckAllowedKeys(ad, "actions[" + idx + "]", new string[]
			{
				"id", "source", "op", "target", "counter", "inputId", "columnId", "descending", "hostActionId", "fieldIds"
			}, out error)) return false;

			string id, src, op, target, counter, inputId, colId, hostId;
			if (!TryGetString(ad, "id", true, out id, out error)) return false;
			if (!TryGetString(ad, "source", true, out src, out error)) return false;
			if (!TryGetString(ad, "op", true, out op, out error)) return false;
			if (!TryGetOptionalRefString(ad, "target", out target, out error)) return false;
			if (!TryGetOptionalRefString(ad, "counter", out counter, out error)) return false;
			if (!TryGetOptionalRefString(ad, "inputId", out inputId, out error)) return false;
			if (!TryGetOptionalRefString(ad, "columnId", out colId, out error)) return false;
			if (!TryGetOptionalRefString(ad, "hostActionId", out hostId, out error)) return false;

			bool desc = false;
			object rawDesc;
			if (ad.TryGetValue("descending", out rawDesc) && rawDesc != null)
			{
				if (!(rawDesc is bool)) { error = "ERR_TYPE_BOOL: descending 必须是布尔值"; return false; }
				desc = (bool)rawDesc;
			}

			act = new ActionSpec
			{
				Id = id.Trim(),
				Source = src.Trim(),
				Op = op.Trim(),
				Target = target.Trim(),
				Counter = counter.Trim(),
				InputId = inputId.Trim(),
				ColumnId = colId.Trim(),
				Descending = desc,
				HostActionId = hostId.Trim()
			};

			object rawFields;
			if (ad.TryGetValue("fieldIds", out rawFields) && rawFields != null)
			{
				List<object> fl = rawFields as List<object>;
				if (fl == null) { error = "ERR_FIELD_IDS: fieldIds 必须是字符串数组"; return false; }
				for (int i = 0; i < fl.Count; i++)
				{
					string fi = fl[i] as string;
					if (fi == null) { error = "ERR_FIELD_ID_ITEM: fieldIds 元素必须是字符串"; return false; }
					act.FieldIds.Add(fi.Trim());
				}
			}
			return true;
		}

		internal static bool ValidateSpec(FormSpec spec, out string error)
		{
			error = "";
			if (spec == null) { error = "ERR_NULL_SPEC: 规格为空"; return false; }
			if (spec.Version != 1) { error = "ERR_VERSION: 仅支持 v=1"; return false; }
			if (string.IsNullOrWhiteSpace(spec.Title) || spec.Title.Trim().Length > 60)
			{
				error = "ERR_TITLE_LEN: 标题长度必须为 1–60 字";
				return false;
			}
			if (!AllowedLayouts.Contains(spec.Layout ?? ""))
			{
				error = "ERR_LAYOUT: 不支持的布局 '" + spec.Layout + "'";
				return false;
			}
			if (!AllowedThemes.Contains(spec.Theme ?? ""))
			{
				error = "ERR_THEME: 不支持的主题 '" + spec.Theme + "'";
				return false;
			}
			if (spec.Controls == null || spec.Controls.Count == 0 || spec.Controls.Count > MaxControls)
			{
				error = string.Format("ERR_CONTROL_COUNT: 控件数量必须为 1–{0}，当前 {1}", MaxControls, spec.Controls == null ? 0 : spec.Controls.Count);
				return false;
			}
			if (spec.Actions != null && spec.Actions.Count > MaxActions)
			{
				error = string.Format("ERR_ACTION_COUNT: 动作数量超过上限 {0}", MaxActions);
				return false;
			}

			Dictionary<string, ControlSpec> ctrlById = new Dictionary<string, ControlSpec>(StringComparer.OrdinalIgnoreCase);
			for (int i = 0; i < spec.Controls.Count; i++)
			{
				ControlSpec c = spec.Controls[i];
				if (c == null || !ValidIdRegex.IsMatch(c.Id ?? ""))
				{
					error = "ERR_CONTROL_ID: 非法控件 ID '" + (c == null ? "" : c.Id) + "'";
					return false;
				}
				if (ctrlById.ContainsKey(c.Id))
				{
					error = "ERR_DUPLICATE_CONTROL_ID: 重复控件 ID '" + c.Id + "'";
					return false;
				}
				if (!AllowedControlKinds.Contains(c.Kind ?? ""))
				{
					error = "ERR_CONTROL_KIND: 不支持的控件类型 '" + c.Kind + "'";
					return false;
				}
				if (string.Equals(c.Kind, "grid", StringComparison.OrdinalIgnoreCase))
				{
					HashSet<string> colIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					for (int k = 0; k < c.Columns.Count; k++)
					{
						ColumnSpec col = c.Columns[k];
						if (!ValidIdRegex.IsMatch(col.Id ?? "") || !colIds.Add(col.Id))
						{
							error = "ERR_COLUMN_ID: 表格列 ID 非法或重复 '" + col.Id + "'";
							return false;
						}
						if (!AllowedColumnKinds.Contains(col.Kind ?? ""))
						{
							error = "ERR_COLUMN_KIND: 不支持的列类型 '" + col.Kind + "'";
							return false;
						}
					}
				}
				ctrlById[c.Id] = c;
			}

			HashSet<string> actIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			HashSet<string> usedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (spec.Actions != null)
			{
				for (int i = 0; i < spec.Actions.Count; i++)
				{
					ActionSpec a = spec.Actions[i];
					if (a == null || !ValidIdRegex.IsMatch(a.Id ?? "") || !actIds.Add(a.Id))
					{
						error = "ERR_ACTION_ID: 动作 ID 非法或重复 '" + (a == null ? "" : a.Id) + "'";
						return false;
					}
					if (!AllowedOps.Contains(a.Op ?? ""))
					{
						error = "ERR_ACTION_OP: 不支持的动作操作 '" + a.Op + "'";
						return false;
					}
					ControlSpec srcCtrl;
					if (!ctrlById.TryGetValue(a.Source ?? "", out srcCtrl) || !string.Equals(srcCtrl.Kind, "button", StringComparison.OrdinalIgnoreCase))
					{
						error = "ERR_ACTION_SOURCE: 动作 '" + a.Id + "' 的 source 必须是已存在的 button 控件";
						return false;
					}
					if (!usedSources.Add(a.Source))
					{
						error = "ERR_DUPLICATE_SOURCE: 按钮 '" + a.Source + "' 不能绑定多条动作";
						return false;
					}
					if (!string.IsNullOrEmpty(a.Target) && !ctrlById.ContainsKey(a.Target))
					{
						error = "ERR_ACTION_TARGET: 动作 '" + a.Id + "' 指向不存在的目标控件 '" + a.Target + "'";
						return false;
					}
					if (!string.IsNullOrEmpty(a.Counter) && !ctrlById.ContainsKey(a.Counter))
					{
						error = "ERR_ACTION_COUNTER: 动作 '" + a.Id + "' 指向不存在的计数控件 '" + a.Counter + "'";
						return false;
					}
					if (!string.IsNullOrEmpty(a.InputId) && !ctrlById.ContainsKey(a.InputId))
					{
						error = "ERR_ACTION_INPUT: 动作 '" + a.Id + "' 指向不存在的输入控件 '" + a.InputId + "'";
						return false;
					}
				}
			}
			return true;
		}

		// ================== 原子增量补丁（多轮修改不丢旧数据） ==================
		internal static bool TryApplyPatch(FormSpec current, string patchText, out FormSpec next, out string summary, out string error)
		{
			next = null;
			summary = "";
			if (current == null) { error = "ERR_NULL_CURRENT: 当前规格为空"; return false; }

			Dictionary<string, object> root;
			if (!StrictJsonParser.TryParseObject(patchText, MaxSpecBytes, MaxJsonDepth, out root, out error))
			{
				return false;
			}
			if (!CheckAllowedKeys(root, "Patch", new string[] { "changes" }, out error)) return false;
			object rawChanges;
			if (!root.TryGetValue("changes", out rawChanges) || !(rawChanges is List<object>))
			{
				error = "ERR_MISSING_CHANGES: 补丁缺少 changes 数组";
				return false;
			}
			List<object> changes = (List<object>)rawChanges;
			if (changes.Count == 0 || changes.Count > 16)
			{
				error = "ERR_CHANGE_COUNT: 单批变更数量必须为 1–16";
				return false;
			}

			FormSpec candidate = current.Clone();
			List<string> notes = new List<string>();
			HashSet<string> touchedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			for (int i = 0; i < changes.Count; i++)
			{
				Dictionary<string, object> ch = changes[i] as Dictionary<string, object>;
				if (ch == null) { error = "ERR_CHANGE_ITEM: changes[" + i + "] 必须是对象"; return false; }
				string op;
				if (!TryGetString(ch, "op", true, out op, out error)) return false;
				op = op.Trim().ToLowerInvariant();

				if (op == "settext")
				{
					if (!CheckAllowedKeys(ch, "setText", new string[] { "op", "id", "value" }, out error)) return false;
					string id, val;
					if (!TryGetString(ch, "id", true, out id, out error)) return false;
					if (!TryGetString(ch, "value", true, out val, out error)) return false;
					if (!touchedTargets.Add("text:" + id)) { error = "ERR_CONFLICT_CHANGE: 同一控件 '" + id + "' 被修改两次"; return false; }
					ControlSpec ctrl = FormRuntime.FindControl(candidate, id);
					if (ctrl == null) { error = "ERR_NOT_FOUND: 未找到控件 '" + id + "'"; return false; }
					ctrl.Text = val.Trim();
					notes.Add(string.Format("将控件 {0} 文字改为“{1}”", id, ctrl.Text));
				}
				else if (op == "settheme")
				{
					if (!CheckAllowedKeys(ch, "setTheme", new string[] { "op", "value" }, out error)) return false;
					string val;
					if (!TryGetString(ch, "value", true, out val, out error)) return false;
					val = val.Trim().ToLowerInvariant();
					if (!AllowedThemes.Contains(val)) { error = "ERR_THEME: 不支持的主题 '" + val + "'"; return false; }
					candidate.Theme = val;
					notes.Add("切换主题为 " + val);
				}
				else if (op == "settitle")
				{
					if (!CheckAllowedKeys(ch, "setTitle", new string[] { "op", "value" }, out error)) return false;
					string val;
					if (!TryGetString(ch, "value", true, out val, out error)) return false;
					candidate.Title = val.Trim();
					notes.Add("窗口标题改为“" + candidate.Title + "”");
				}
				else if (op == "addcolumn")
				{
					if (!CheckAllowedKeys(ch, "addColumn", new string[] { "op", "gridId", "id", "text", "kind", "min", "max", "includeInAverage" }, out error)) return false;
					string gridId, colId, colText, colKind;
					if (!TryGetString(ch, "gridId", true, out gridId, out error)) return false;
					if (!TryGetString(ch, "id", true, out colId, out error)) return false;
					if (!TryGetString(ch, "text", true, out colText, out error)) return false;
					if (!TryGetString(ch, "kind", false, out colKind, out error)) return false;
					bool hasMin, hasMax;
					decimal minV, maxV;
					if (!TryGetDecimal(ch, "min", out hasMin, out minV, out error)) return false;
					if (!TryGetDecimal(ch, "max", out hasMax, out maxV, out error)) return false;
					bool includeAvg = true;
					object rawInc;
					if (ch.TryGetValue("includeInAverage", out rawInc) && rawInc is bool) includeAvg = (bool)rawInc;

					ControlSpec grid = FormRuntime.FindControl(candidate, gridId);
					if (grid == null || !string.Equals(grid.Kind, "grid", StringComparison.OrdinalIgnoreCase))
					{
						error = "ERR_GRID_NOT_FOUND: 未找到表格 '" + gridId + "'";
						return false;
					}
					ColumnSpec newCol = new ColumnSpec
					{
						Id = colId.Trim(),
						Text = colText.Trim(),
						Kind = string.IsNullOrWhiteSpace(colKind) ? "number" : colKind.Trim().ToLowerInvariant(),
						HasMin = hasMin,
						MinValue = minV,
						HasMax = hasMax,
						MaxValue = maxV
					};
					// 插在 average 列之前，并同步加入 average 的 SourceColumns 与录入输入框
					int insertIdx = grid.Columns.Count;
					for (int k = 0; k < grid.Columns.Count; k++)
					{
						if (string.Equals(grid.Columns[k].Kind, "average", StringComparison.OrdinalIgnoreCase))
						{
							insertIdx = k;
							if (includeAvg && string.Equals(newCol.Kind, "number", StringComparison.OrdinalIgnoreCase))
							{
								grid.Columns[k].SourceColumns.Add(newCol.Id);
							}
							break;
						}
					}
					grid.Columns.Insert(insertIdx, newCol);
					// 同步增加对应的输入控件并挂接到 addRow 动作
					string inputCtrlId = "in_" + newCol.Id;
					if (FormRuntime.FindControl(candidate, inputCtrlId) == null)
					{
						int gridCtrlIdx = candidate.Controls.IndexOf(grid);
						ControlSpec inputCtrl = new ControlSpec
						{
							Id = inputCtrlId,
							Kind = string.Equals(newCol.Kind, "number", StringComparison.OrdinalIgnoreCase) ? "number" : "text",
							Text = newCol.Text,
							HasMin = newCol.HasMin,
							MinValue = newCol.MinValue,
							HasMax = newCol.HasMax,
							MaxValue = newCol.MaxValue
						};
						if (gridCtrlIdx > 0) candidate.Controls.Insert(gridCtrlIdx, inputCtrl);
						else candidate.Controls.Add(inputCtrl);
					}
					for (int a = 0; a < candidate.Actions.Count; a++)
					{
						if (string.Equals(candidate.Actions[a].Op, "addrow", StringComparison.OrdinalIgnoreCase) &&
							string.Equals(candidate.Actions[a].Target, grid.Id, StringComparison.OrdinalIgnoreCase))
						{
							if (!candidate.Actions[a].FieldIds.Contains(inputCtrlId))
							{
								candidate.Actions[a].FieldIds.Add(inputCtrlId);
							}
						}
					}
					notes.Add(string.Format("表格 {0} 新增列“{1}”({2})", grid.Id, newCol.Text, newCol.Id));
				}
				else if (op == "setdecimals")
				{
					if (!CheckAllowedKeys(ch, "setDecimals", new string[] { "op", "gridId", "columnId", "value" }, out error)) return false;
					string gridId, colId;
					if (!TryGetString(ch, "gridId", true, out gridId, out error)) return false;
					if (!TryGetString(ch, "columnId", true, out colId, out error)) return false;
					bool hasV; decimal dv;
					if (!TryGetDecimal(ch, "value", out hasV, out dv, out error) || !hasV || dv < 0 || dv > 4)
					{
						error = "ERR_DECIMALS: 小数位数必须为 0–4";
						return false;
					}
					ControlSpec grid = FormRuntime.FindControl(candidate, gridId);
					if (grid == null) { error = "ERR_GRID_NOT_FOUND"; return false; }
					ColumnSpec targetCol = null;
					for (int k = 0; k < grid.Columns.Count; k++)
					{
						if (string.Equals(grid.Columns[k].Id, colId, StringComparison.OrdinalIgnoreCase)) { targetCol = grid.Columns[k]; break; }
					}
					if (targetCol == null) { error = "ERR_COL_NOT_FOUND"; return false; }
					targetCol.Decimals = (int)dv;
					notes.Add(string.Format("列“{0}”保留 {1} 位小数", targetCol.Text, targetCol.Decimals));
				}
				else if (op == "addcontrol")
				{
					if (!CheckAllowedKeys(ch, "addControl", new string[] { "op", "control" }, out error)) return false;
					Dictionary<string, object> cd = ch.ContainsKey("control") ? ch["control"] as Dictionary<string, object> : null;
					if (cd == null) { error = "ERR_MISSING_CONTROL: 缺少 control 对象"; return false; }
					ControlSpec newCtrl;
					if (!TryReadControl(cd, candidate.Controls.Count, out newCtrl, out error)) return false;
					candidate.Controls.Add(newCtrl);
					notes.Add("新增控件 " + newCtrl.Id);
				}
				else if (op == "removecontrol")
				{
					if (!CheckAllowedKeys(ch, "removeControl", new string[] { "op", "id" }, out error)) return false;
					string id;
					if (!TryGetString(ch, "id", true, out id, out error)) return false;
					ControlSpec existing = FormRuntime.FindControl(candidate, id);
					if (existing == null) { error = "ERR_NOT_FOUND: 未找到控件 '" + id + "'"; return false; }
					candidate.Controls.Remove(existing);
					notes.Add("移除控件 " + id);
				}
				else
				{
					error = "ERR_UNSUPPORTED_PATCH_OP: 不支持的补丁操作 '" + op + "'";
					return false;
				}
			}

			if (!ValidateSpec(candidate, out error))
			{
				return false;
			}
			next = candidate;
			summary = string.Join("；", notes.ToArray());
			return true;
		}

		// ================== 内置高频模板直达（0 模型调用秒出） ==================
		internal static bool TryMatchBuiltinTemplate(string goal, out FormSpec spec, out string templateName)
		{
			spec = null;
			templateName = "";
			string g = (goal ?? "").Trim();
			if (string.IsNullOrEmpty(g)) return false;
			if (g.IndexOf("计数器", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				spec = CreateCounterTemplate();
				templateName = "课堂计数器模板";
				return true;
			}
			if (g.IndexOf("成绩", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				spec = CreateGradeManagerTemplate();
				templateName = "学生成绩管理模板";
				return true;
			}
			if (g.IndexOf("倒计时", StringComparison.OrdinalIgnoreCase) >= 0 || g.IndexOf("番茄", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				spec = CreateTimerTemplate();
				templateName = "倒计时模板";
				return true;
			}
			return false;
		}

		internal static FormSpec CreateCounterTemplate()
		{
			FormSpec s = new FormSpec { Version = 1, Title = "课堂计数器", Layout = "stack", Theme = "light" };
			s.Controls.Add(new ControlSpec { Id = "value", Kind = "numberLabel", Text = "当前值", DefaultValue = "0" });
			s.Controls.Add(new ControlSpec { Id = "plus", Kind = "button", Text = "加一" });
			s.Controls.Add(new ControlSpec { Id = "minus", Kind = "button", Text = "减一" });
			s.Controls.Add(new ControlSpec { Id = "reset", Kind = "button", Text = "清零" });
			s.Controls.Add(new ControlSpec { Id = "count", Kind = "numberLabel", Text = "累计操作次数", DefaultValue = "0" });
			s.Actions.Add(new ActionSpec { Id = "inc", Source = "plus", Op = "increment", Target = "value", Counter = "count" });
			s.Actions.Add(new ActionSpec { Id = "dec", Source = "minus", Op = "decrement", Target = "value", Counter = "count" });
			s.Actions.Add(new ActionSpec { Id = "clear", Source = "reset", Op = "clearPair", Target = "value", Counter = "count" });
			return s;
		}

		internal static FormSpec CreateGradeManagerTemplate()
		{
			FormSpec s = new FormSpec { Version = 1, Title = "学生成绩管理", Layout = "stack", Theme = "light" };
			s.Controls.Add(new ControlSpec { Id = "in_id", Kind = "text", Text = "学号 / 编号" });
			s.Controls.Add(new ControlSpec { Id = "in_name", Kind = "text", Text = "姓名" });
			s.Controls.Add(new ControlSpec { Id = "in_chinese", Kind = "number", Text = "语文 (0–100)", HasMin = true, MinValue = 0, HasMax = true, MaxValue = 100 });
			s.Controls.Add(new ControlSpec { Id = "in_math", Kind = "number", Text = "数学 (0–100)", HasMin = true, MinValue = 0, HasMax = true, MaxValue = 100 });
			s.Controls.Add(new ControlSpec { Id = "in_english", Kind = "number", Text = "英语 (0–100)", HasMin = true, MinValue = 0, HasMax = true, MaxValue = 100 });
			s.Controls.Add(new ControlSpec { Id = "btnAdd", Kind = "button", Text = "添加记录" });
			s.Controls.Add(new ControlSpec { Id = "btnDel", Kind = "button", Text = "删除选中行" });
			s.Controls.Add(new ControlSpec { Id = "btnSort", Kind = "button", Text = "按平均分降序" });
			s.Controls.Add(new ControlSpec { Id = "btnExport", Kind = "button", Text = "导出 CSV" });
			s.Controls.Add(new ControlSpec { Id = "searchBox", Kind = "text", Text = "搜索（编号或姓名）" });
			s.Controls.Add(new ControlSpec { Id = "btnSearch", Kind = "button", Text = "筛选" });
			s.Controls.Add(new ControlSpec { Id = "btnClearSearch", Kind = "button", Text = "显示全部" });

			ControlSpec grid = new ControlSpec { Id = "grades", Kind = "grid", Text = "成绩明细表" };
			grid.Columns.Add(new ColumnSpec { Id = "id", Text = "编号", Kind = "text" });
			grid.Columns.Add(new ColumnSpec { Id = "name", Text = "姓名", Kind = "text" });
			grid.Columns.Add(new ColumnSpec { Id = "chinese", Text = "语文", Kind = "number", HasMin = true, MinValue = 0, HasMax = true, MaxValue = 100 });
			grid.Columns.Add(new ColumnSpec { Id = "math", Text = "数学", Kind = "number", HasMin = true, MinValue = 0, HasMax = true, MaxValue = 100 });
			grid.Columns.Add(new ColumnSpec { Id = "english", Text = "英语", Kind = "number", HasMin = true, MinValue = 0, HasMax = true, MaxValue = 100 });
			grid.Columns.Add(new ColumnSpec
			{
				Id = "avg",
				Text = "平均分",
				Kind = "average",
				Decimals = 1,
				SourceColumns = new List<string> { "chinese", "math", "english" }
			});
			s.Controls.Add(grid);
			s.Controls.Add(new ControlSpec { Id = "avgChart", Kind = "bar", Text = "平均分对比图", DataSourceId = "grades", LabelColumn = "name", ValueColumn = "avg" });

			s.Actions.Add(new ActionSpec
			{
				Id = "actAdd",
				Source = "btnAdd",
				Op = "addRow",
				Target = "grades",
				FieldIds = new List<string> { "in_id", "in_name", "in_chinese", "in_math", "in_english" }
			});
			s.Actions.Add(new ActionSpec { Id = "actDel", Source = "btnDel", Op = "deleteSelectedRow", Target = "grades" });
			s.Actions.Add(new ActionSpec { Id = "actSort", Source = "btnSort", Op = "sortGrid", Target = "grades", ColumnId = "avg", Descending = true });
			s.Actions.Add(new ActionSpec { Id = "actExport", Source = "btnExport", Op = "exportTable", Target = "grades", HostActionId = "exportCsv" });
			s.Actions.Add(new ActionSpec { Id = "actFilter", Source = "btnSearch", Op = "filterGrid", Target = "grades", InputId = "searchBox" });
			s.Actions.Add(new ActionSpec { Id = "actClear", Source = "btnClearSearch", Op = "clearFilter", Target = "grades", InputId = "searchBox" });
			return s;
		}

		internal static FormSpec CreateCalculatorTemplate()
		{
			FormSpec s = new FormSpec { Version = 1, Title = "简易四则计算器", Layout = "stack", Theme = "light" };
			s.Controls.Add(new ControlSpec { Id = "expr", Kind = "text", Text = "输入算式（如 (12+8)*3.5）" });
			s.Controls.Add(new ControlSpec { Id = "btnCalc", Kind = "button", Text = "计算结果" });
			s.Controls.Add(new ControlSpec { Id = "btnReset", Kind = "button", Text = "清零" });
			s.Controls.Add(new ControlSpec { Id = "result", Kind = "numberLabel", Text = "计算结果", DefaultValue = "0" });
			s.Controls.Add(new ControlSpec { Id = "count", Kind = "numberLabel", Text = "累计计算次数", DefaultValue = "0" });
			s.Actions.Add(new ActionSpec { Id = "actCalc", Source = "btnCalc", Op = "calcExpr", Target = "result", InputId = "expr", Counter = "count" });
			s.Actions.Add(new ActionSpec { Id = "actClr", Source = "btnReset", Op = "clearPair", Target = "result", Counter = "count" });
			return s;
		}

		internal static FormSpec CreateTimerTemplate()
		{
			FormSpec s = new FormSpec { Version = 1, Title = "专注倒计时（秒）", Layout = "stack", Theme = "light" };
			s.Controls.Add(new ControlSpec { Id = "remain", Kind = "numberLabel", Text = "剩余秒数", DefaultValue = "1500" });
			s.Controls.Add(new ControlSpec { Id = "btnStart", Kind = "button", Text = "开始计时" });
			s.Controls.Add(new ControlSpec { Id = "btnStop", Kind = "button", Text = "暂停" });
			s.Controls.Add(new ControlSpec { Id = "btnReset", Kind = "button", Text = "重置 25 分钟" });
			s.Actions.Add(new ActionSpec { Id = "actStart", Source = "btnStart", Op = "timerStart", Target = "remain" });
			s.Actions.Add(new ActionSpec { Id = "actStop", Source = "btnStop", Op = "timerStop", Target = "remain" });
			s.Actions.Add(new ActionSpec { Id = "actReset", Source = "btnReset", Op = "timerReset", Target = "remain" });
			return s;
		}

		// ================== 序列化、项目保存与读取（安全临时文件替换） ==================
		internal static string SerializeSpecJson(FormSpec spec)
		{
			StringBuilder sb = new StringBuilder();
			sb.Append("{\r\n");
			sb.Append("  \"v\": ").Append(spec.Version).Append(",\r\n");
			sb.Append("  \"title\": ").Append(JsonString(spec.Title)).Append(",\r\n");
			sb.Append("  \"layout\": ").Append(JsonString(spec.Layout)).Append(",\r\n");
			sb.Append("  \"theme\": ").Append(JsonString(spec.Theme)).Append(",\r\n");
			sb.Append("  \"controls\": [\r\n");
			for (int i = 0; i < spec.Controls.Count; i++)
			{
				ControlSpec c = spec.Controls[i];
				sb.Append("    {\"id\":").Append(JsonString(c.Id))
					.Append(",\"kind\":").Append(JsonString(c.Kind))
					.Append(",\"text\":").Append(JsonString(c.Text));
				if (!string.IsNullOrEmpty(c.DefaultValue)) sb.Append(",\"defaultValue\":").Append(JsonString(c.DefaultValue));
				if (c.HasMin) sb.Append(",\"min\":").Append(c.MinValue.ToString(CultureInfo.InvariantCulture));
				if (c.HasMax) sb.Append(",\"max\":").Append(c.MaxValue.ToString(CultureInfo.InvariantCulture));
				if (c.Decimals > 0) sb.Append(",\"decimals\":").Append(c.Decimals);
				if (!string.IsNullOrEmpty(c.DataSourceId)) sb.Append(",\"dataSourceId\":").Append(JsonString(c.DataSourceId));
				if (!string.IsNullOrEmpty(c.LabelColumn)) sb.Append(",\"labelColumn\":").Append(JsonString(c.LabelColumn));
				if (!string.IsNullOrEmpty(c.ValueColumn)) sb.Append(",\"valueColumn\":").Append(JsonString(c.ValueColumn));
				if (c.Options != null && c.Options.Count > 0)
				{
					sb.Append(",\"options\":[");
					for (int k = 0; k < c.Options.Count; k++)
					{
						if (k > 0) sb.Append(',');
						sb.Append(JsonString(c.Options[k]));
					}
					sb.Append(']');
				}
				if (c.Columns != null && c.Columns.Count > 0)
				{
					sb.Append(",\"columns\":[");
					for (int k = 0; k < c.Columns.Count; k++)
					{
						ColumnSpec col = c.Columns[k];
						if (k > 0) sb.Append(',');
						sb.Append("{\"id\":").Append(JsonString(col.Id))
							.Append(",\"text\":").Append(JsonString(col.Text))
							.Append(",\"kind\":").Append(JsonString(col.Kind));
						if (col.HasMin) sb.Append(",\"min\":").Append(col.MinValue.ToString(CultureInfo.InvariantCulture));
						if (col.HasMax) sb.Append(",\"max\":").Append(col.MaxValue.ToString(CultureInfo.InvariantCulture));
						if (col.Decimals != 1) sb.Append(",\"decimals\":").Append(col.Decimals);
						if (col.SourceColumns != null && col.SourceColumns.Count > 0)
						{
							sb.Append(",\"sourceColumns\":[");
							for (int s = 0; s < col.SourceColumns.Count; s++)
							{
								if (s > 0) sb.Append(',');
								sb.Append(JsonString(col.SourceColumns[s]));
							}
							sb.Append(']');
						}
						sb.Append('}');
					}
					sb.Append(']');
				}
				sb.Append('}');
				if (i + 1 < spec.Controls.Count) sb.Append(',');
				sb.Append("\r\n");
			}
			sb.Append("  ],\r\n  \"actions\": [\r\n");
			for (int i = 0; i < spec.Actions.Count; i++)
			{
				ActionSpec a = spec.Actions[i];
				sb.Append("    {\"id\":").Append(JsonString(a.Id))
					.Append(",\"source\":").Append(JsonString(a.Source))
					.Append(",\"op\":").Append(JsonString(a.Op));
				if (!string.IsNullOrEmpty(a.Target)) sb.Append(",\"target\":").Append(JsonString(a.Target));
				if (!string.IsNullOrEmpty(a.Counter)) sb.Append(",\"counter\":").Append(JsonString(a.Counter));
				if (!string.IsNullOrEmpty(a.InputId)) sb.Append(",\"inputId\":").Append(JsonString(a.InputId));
				if (!string.IsNullOrEmpty(a.ColumnId)) sb.Append(",\"columnId\":").Append(JsonString(a.ColumnId));
				if (a.Descending) sb.Append(",\"descending\":true");
				if (!string.IsNullOrEmpty(a.HostActionId)) sb.Append(",\"hostActionId\":").Append(JsonString(a.HostActionId));
				if (a.FieldIds != null && a.FieldIds.Count > 0)
				{
					sb.Append(",\"fieldIds\":[");
					for (int k = 0; k < a.FieldIds.Count; k++)
					{
						if (k > 0) sb.Append(',');
						sb.Append(JsonString(a.FieldIds[k]));
					}
					sb.Append(']');
				}
				sb.Append('}');
				if (i + 1 < spec.Actions.Count) sb.Append(',');
				sb.Append("\r\n");
			}
			sb.Append("  ]\r\n}");
			return sb.ToString();
		}

		internal static void SaveProject(string path, FormProject project)
		{
			if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("保存路径不能为空");
			if (project == null || project.Spec == null) throw new ArgumentNullException("project");
			string err;
			if (!ValidateSpec(project.Spec, out err)) throw new InvalidOperationException("规格校验失败：" + err);

			StringBuilder sb = new StringBuilder();
			sb.Append("{\r\n");
			sb.Append("  \"formatVersion\": 1,\r\n");
			sb.Append("  \"projectId\": ").Append(JsonString(project.ProjectId)).Append(",\r\n");
			sb.Append("  \"revision\": ").Append(project.Revision).Append(",\r\n");
			sb.Append("  \"spec\": ").Append(SerializeSpecJson(project.Spec)).Append("\r\n");
			sb.Append("}\r\n");

			string content = sb.ToString();
			string dir = Path.GetDirectoryName(Path.GetFullPath(path));
			if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

			string tmpPath = path + ".tmp_" + Guid.NewGuid().ToString("N").Substring(0, 8);
			try
			{
				File.WriteAllText(tmpPath, content, new UTF8Encoding(false));
				// 重读验证完整有效后再替换原文件，绝不先删旧文件
				FormProject verify = LoadProject(tmpPath);
				if (verify == null || verify.Spec == null) throw new IOException("重读校验失败");

				if (File.Exists(path))
				{
					string bakPath = path + ".bak_" + Guid.NewGuid().ToString("N").Substring(0, 6);
					File.Replace(tmpPath, path, bakPath, true);
					try { if (File.Exists(bakPath)) File.Delete(bakPath); } catch { }
				}
				else
				{
					File.Move(tmpPath, path);
				}
				project.SourceFilePath = path;
				project.IsDirty = false;
			}
			finally
			{
				try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
			}
		}

		internal static FormProject LoadProject(string path)
		{
			if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
				throw new FileNotFoundException("项目文件不存在", path);
			FileInfo fi = new FileInfo(path);
			if (fi.Length > MaxProjectFileBytes)
				throw new InvalidOperationException("项目文件超过大小上限 128 KiB");

			string raw = File.ReadAllText(path, Encoding.UTF8);
			Dictionary<string, object> root;
			string error;
			if (!StrictJsonParser.TryParseObject(raw, MaxProjectFileBytes, MaxJsonDepth + 2, out root, out error))
				throw new InvalidOperationException("项目文件解析失败：" + error);

			if (!CheckAllowedKeys(root, "ProjectFile", new string[] { "formatVersion", "projectId", "revision", "spec" }, out error))
				throw new InvalidOperationException(error);

			bool hasFmt; decimal fmtV;
			if (!TryGetDecimal(root, "formatVersion", out hasFmt, out fmtV, out error) || !hasFmt || fmtV != 1m)
				throw new InvalidOperationException("不支持的项目格式版本");

			string pid;
			if (!TryGetString(root, "projectId", true, out pid, out error)) throw new InvalidOperationException(error);
			bool hasRev; decimal revV;
			if (!TryGetDecimal(root, "revision", out hasRev, out revV, out error) || !hasRev || revV < 1m)
				throw new InvalidOperationException("项目修订号无效");

			Dictionary<string, object> specDict = root.ContainsKey("spec") ? root["spec"] as Dictionary<string, object> : null;
			if (specDict == null) throw new InvalidOperationException("项目文件缺少 spec");

			FormSpec spec;
			if (!TryReadSpecFromDict(specDict, out spec, out error))
				throw new InvalidOperationException("项目规格无效：" + error);

			return new FormProject
			{
				ProjectId = pid,
				Revision = (long)revV,
				Spec = spec,
				State = FormState.CreateInitial(spec),
				SourceFilePath = path,
				IsDirty = false
			};
		}

		// ================== 确定性 C# 源码生成（主窗与独立 EXE 100% 同源） ==================
		internal static string ReadEmbeddedFormRuntimeSource()
		{
			Assembly asm = typeof(FormProject).Assembly;
			using (Stream stream = asm.GetManifestResourceStream(RuntimeResourceName))
			{
				if (stream == null)
				{
					throw new InvalidOperationException("缺少内嵌运行库资源 " + RuntimeResourceName + "，无法导出独立源码");
				}
				using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
				{
					return reader.ReadToEnd();
				}
			}
		}

		internal static IDictionary<string, string> EmitSources(FormSpec spec)
		{
			string err;
			if (!ValidateSpec(spec, out err))
			{
				throw new InvalidOperationException("规格校验失败，无法生成源码：" + err);
			}
			string runtimeSource = ReadEmbeddedFormRuntimeSource();
			string programSource = BuildProgramCs(spec);
			Dictionary<string, string> files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			files["Program.cs"] = programSource;
			files["FormRuntime.cs"] = runtimeSource;
			return files;
		}

		private static string BuildProgramCs(FormSpec spec)
		{
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("using System;");
			sb.AppendLine("using System.Collections.Generic;");
			sb.AppendLine("using System.Drawing;");
			sb.AppendLine("using System.IO;");
			sb.AppendLine("using System.Text;");
			sb.AppendLine("using System.Windows.Forms;");
			sb.AppendLine();
			sb.AppendLine("namespace AiDesk");
			sb.AppendLine("{");
			sb.AppendLine("\tinternal static class Program");
			sb.AppendLine("\t{");
			sb.AppendLine("\t\t[STAThread]");
			sb.AppendLine("\t\tprivate static void Main()");
			sb.AppendLine("\t\t{");
			sb.AppendLine("\t\t\tFormRuntime.EnableHighDpi();");
			sb.AppendLine("\t\t\tApplication.EnableVisualStyles();");
			sb.AppendLine("\t\t\tApplication.SetCompatibleTextRenderingDefault(false);");
			sb.AppendLine("\t\t\tFormSpec spec = BuildSpec();");
			sb.AppendLine("\t\t\tFormState state = FormState.CreateInitial(spec);");
			sb.AppendLine("\t\t\tForm win = new Form();");
			sb.AppendLine("\t\t\twin.Text = " + CSharpString(spec.Title) + ";");
			sb.AppendLine("\t\t\twin.StartPosition = FormStartPosition.CenterScreen;");
			sb.AppendLine("\t\t\tfloat dpiScale = 1f;");
			sb.AppendLine("\t\t\ttry { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) { dpiScale = Math.Max(1f, g.DpiX / 96f); } } catch { }");
			sb.AppendLine("\t\t\tRectangle wa = Screen.PrimaryScreen.WorkingArea;");
			sb.AppendLine("\t\t\twin.ClientSize = new Size(Math.Min(wa.Width - 60, (int)(780 * dpiScale)), Math.Min(wa.Height - 60, (int)(620 * dpiScale)));");
			sb.AppendLine("\t\t\twin.MinimumSize = new Size(Math.Min(wa.Width - 40, (int)(480 * dpiScale)), Math.Min(wa.Height - 40, (int)(380 * dpiScale)));");
			sb.AppendLine("\t\t\tAction<string> localHostCallback = delegate(string payload)");
			sb.AppendLine("\t\t\t{");
			sb.AppendLine("\t\t\t\tstring[] parts = (payload ?? \"\").Split('|');");
			sb.AppendLine("\t\t\t\tstring act = parts.Length > 0 ? parts[0] : \"\";");
			sb.AppendLine("\t\t\t\tstring targetId = parts.Length > 1 ? parts[1] : \"\";");
			sb.AppendLine("\t\t\t\tif (string.Equals(act, \"exportCsv\", StringComparison.OrdinalIgnoreCase) || string.Equals(act, \"exportTable\", StringComparison.OrdinalIgnoreCase))");
			sb.AppendLine("\t\t\t\t{");
			sb.AppendLine("\t\t\t\t\tControlSpec gs = FormRuntime.FindControl(spec, targetId);");
			sb.AppendLine("\t\t\t\t\tif (gs == null) return;");
			sb.AppendLine("\t\t\t\t\tusing (SaveFileDialog sfd = new SaveFileDialog())");
			sb.AppendLine("\t\t\t\t\t{");
			sb.AppendLine("\t\t\t\t\t\tsfd.Filter = \"CSV 表格 (*.csv)|*.csv\";");
			sb.AppendLine("\t\t\t\t\t\tsfd.FileName = \"导出数据.csv\";");
			sb.AppendLine("\t\t\t\t\t\tif (sfd.ShowDialog(win) == DialogResult.OK)");
			sb.AppendLine("\t\t\t\t\t\t{");
			sb.AppendLine("\t\t\t\t\t\t\tstring csv = FormRuntime.ExportGridToCsv(gs, state);");
			sb.AppendLine("\t\t\t\t\t\t\tFile.WriteAllText(sfd.FileName, csv, new UTF8Encoding(true));");
			sb.AppendLine("\t\t\t\t\t\t\tMessageBox.Show(win, \"已导出至：\" + sfd.FileName, \"导出成功\", MessageBoxButtons.OK, MessageBoxIcon.Information);");
			sb.AppendLine("\t\t\t\t\t\t}");
			sb.AppendLine("\t\t\t\t\t}");
			sb.AppendLine("\t\t\t\t}");
			sb.AppendLine("\t\t\t\telse");
			sb.AppendLine("\t\t\t\t{");
			sb.AppendLine("\t\t\t\t\tMessageBox.Show(win, \"独立程序不包含宿主跨应用权限（动作：\" + act + \"）\", \"提示\", MessageBoxButtons.OK, MessageBoxIcon.Information);");
			sb.AppendLine("\t\t\t\t}");
			sb.AppendLine("\t\t\t};");
			sb.AppendLine("\t\t\tControl view = FormRuntime.BuildView(spec, state, localHostCallback);");
			sb.AppendLine("\t\t\twin.Controls.Add(view);");
			sb.AppendLine("\t\t\tApplication.Run(win);");
			sb.AppendLine("\t\t}");
			sb.AppendLine();
			sb.AppendLine("\t\tprivate static FormSpec BuildSpec()");
			sb.AppendLine("\t\t{");
			sb.AppendLine("\t\t\tFormSpec s = new FormSpec();");
			sb.AppendLine("\t\t\ts.Version = 1;");
			sb.AppendLine("\t\t\ts.Title = " + CSharpString(spec.Title) + ";");
			sb.AppendLine("\t\t\ts.Layout = " + CSharpString(spec.Layout) + ";");
			sb.AppendLine("\t\t\ts.Theme = " + CSharpString(spec.Theme) + ";");
			for (int i = 0; i < spec.Controls.Count; i++)
			{
				ControlSpec c = spec.Controls[i];
				string v = "c" + i;
				sb.AppendLine("\t\t\tControlSpec " + v + " = new ControlSpec();");
				sb.AppendLine("\t\t\t" + v + ".Id = " + CSharpString(c.Id) + ";");
				sb.AppendLine("\t\t\t" + v + ".Kind = " + CSharpString(c.Kind) + ";");
				sb.AppendLine("\t\t\t" + v + ".Text = " + CSharpString(c.Text) + ";");
				if (!string.IsNullOrEmpty(c.DefaultValue)) sb.AppendLine("\t\t\t" + v + ".DefaultValue = " + CSharpString(c.DefaultValue) + ";");
				if (c.HasMin) sb.AppendLine("\t\t\t" + v + ".HasMin = true; " + v + ".MinValue = " + c.MinValue.ToString(CultureInfo.InvariantCulture) + "m;");
				if (c.HasMax) sb.AppendLine("\t\t\t" + v + ".HasMax = true; " + v + ".MaxValue = " + c.MaxValue.ToString(CultureInfo.InvariantCulture) + "m;");
				if (c.Decimals > 0) sb.AppendLine("\t\t\t" + v + ".Decimals = " + c.Decimals + ";");
				if (!string.IsNullOrEmpty(c.DataSourceId)) sb.AppendLine("\t\t\t" + v + ".DataSourceId = " + CSharpString(c.DataSourceId) + ";");
				if (!string.IsNullOrEmpty(c.LabelColumn)) sb.AppendLine("\t\t\t" + v + ".LabelColumn = " + CSharpString(c.LabelColumn) + ";");
				if (!string.IsNullOrEmpty(c.ValueColumn)) sb.AppendLine("\t\t\t" + v + ".ValueColumn = " + CSharpString(c.ValueColumn) + ";");
				for (int k = 0; k < c.Options.Count; k++)
				{
					sb.AppendLine("\t\t\t" + v + ".Options.Add(" + CSharpString(c.Options[k]) + ");");
				}
				for (int k = 0; k < c.Columns.Count; k++)
				{
					ColumnSpec col = c.Columns[k];
					string cv = v + "_col" + k;
					sb.AppendLine("\t\t\tColumnSpec " + cv + " = new ColumnSpec();");
					sb.AppendLine("\t\t\t" + cv + ".Id = " + CSharpString(col.Id) + ";");
					sb.AppendLine("\t\t\t" + cv + ".Text = " + CSharpString(col.Text) + ";");
					sb.AppendLine("\t\t\t" + cv + ".Kind = " + CSharpString(col.Kind) + ";");
					if (col.HasMin) sb.AppendLine("\t\t\t" + cv + ".HasMin = true; " + cv + ".MinValue = " + col.MinValue.ToString(CultureInfo.InvariantCulture) + "m;");
					if (col.HasMax) sb.AppendLine("\t\t\t" + cv + ".HasMax = true; " + cv + ".MaxValue = " + col.MaxValue.ToString(CultureInfo.InvariantCulture) + "m;");
					sb.AppendLine("\t\t\t" + cv + ".Decimals = " + col.Decimals + ";");
					for (int sc = 0; sc < col.SourceColumns.Count; sc++)
					{
						sb.AppendLine("\t\t\t" + cv + ".SourceColumns.Add(" + CSharpString(col.SourceColumns[sc]) + ");");
					}
					sb.AppendLine("\t\t\t" + v + ".Columns.Add(" + cv + ");");
				}
				sb.AppendLine("\t\t\ts.Controls.Add(" + v + ");");
			}
			for (int i = 0; i < spec.Actions.Count; i++)
			{
				ActionSpec a = spec.Actions[i];
				string av = "a" + i;
				sb.AppendLine("\t\t\tActionSpec " + av + " = new ActionSpec();");
				sb.AppendLine("\t\t\t" + av + ".Id = " + CSharpString(a.Id) + ";");
				sb.AppendLine("\t\t\t" + av + ".Source = " + CSharpString(a.Source) + ";");
				sb.AppendLine("\t\t\t" + av + ".Op = " + CSharpString(a.Op) + ";");
				if (!string.IsNullOrEmpty(a.Target)) sb.AppendLine("\t\t\t" + av + ".Target = " + CSharpString(a.Target) + ";");
				if (!string.IsNullOrEmpty(a.Counter)) sb.AppendLine("\t\t\t" + av + ".Counter = " + CSharpString(a.Counter) + ";");
				if (!string.IsNullOrEmpty(a.InputId)) sb.AppendLine("\t\t\t" + av + ".InputId = " + CSharpString(a.InputId) + ";");
				if (!string.IsNullOrEmpty(a.ColumnId)) sb.AppendLine("\t\t\t" + av + ".ColumnId = " + CSharpString(a.ColumnId) + ";");
				if (a.Descending) sb.AppendLine("\t\t\t" + av + ".Descending = true;");
				if (!string.IsNullOrEmpty(a.HostActionId)) sb.AppendLine("\t\t\t" + av + ".HostActionId = " + CSharpString(a.HostActionId) + ";");
				for (int f = 0; f < a.FieldIds.Count; f++)
				{
					sb.AppendLine("\t\t\t" + av + ".FieldIds.Add(" + CSharpString(a.FieldIds[f]) + ");");
				}
				sb.AppendLine("\t\t\ts.Actions.Add(" + av + ");");
			}
			sb.AppendLine("\t\t\treturn s;");
			sb.AppendLine("\t\t}");
			sb.AppendLine("\t}");
			sb.AppendLine("}");
			return sb.ToString();
		}

		internal static string SanitizeSafeFileName(string title)
		{
			string s = (title ?? "").Trim();
			char[] bad = Path.GetInvalidFileNameChars();
			for (int i = 0; i < bad.Length; i++) s = s.Replace(bad[i], '_');
			s = s.Replace(" ", "_").Trim('_');
			if (string.IsNullOrEmpty(s)) s = "CustomTool";
			if (s.Length > 36) s = s.Substring(0, 36);
			return s;
		}

		internal static string ComputeSha256Hex(string filePath)
		{
			using (SHA256 sha = SHA256.Create())
			using (FileStream fs = File.OpenRead(filePath))
			{
				byte[] hash = sha.ComputeHash(fs);
				StringBuilder sb = new StringBuilder(hash.Length * 2);
				for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
				return sb.ToString();
			}
		}

		internal static string BuildExportManifestJson(string exportRoot, List<string> relativePaths)
		{
			StringBuilder sb = new StringBuilder();
			sb.Append("{\r\n  \"formatVersion\": 1,\r\n  \"targetFramework\": \".NET Framework 4.0+ (AnyCPU)\",\r\n  \"files\": [\r\n");
			for (int i = 0; i < relativePaths.Count; i++)
			{
				string rel = relativePaths[i];
				string full = Path.Combine(exportRoot, rel);
				FileInfo fi = new FileInfo(full);
				string sha = ComputeSha256Hex(full);
				sb.Append("    {\"path\":").Append(JsonString(rel.Replace('\\', '/')))
					.Append(",\"size\":").Append(fi.Length)
					.Append(",\"sha256\":").Append(JsonString(sha)).Append('}');
				if (i + 1 < relativePaths.Count) sb.Append(',');
				sb.Append("\r\n");
			}
			sb.Append("  ]\r\n}\r\n");
			return sb.ToString();
		}

		internal static string BuildDesignSystemPrompt()
		{
			return
				"你是 AiDesk 窗体规格设计助手。仅输出一个合法的 JSON 对象，不要输出其他解释或动作标签（严禁 <tool_call>、<code_action>、<office_action>）。\r\n" +
				"顶层字段仅允许：v(必须1), title(1-60字), layout(stack|split|tabs), theme(light|dark|system), controls(数组<=40), actions(数组<=32)。\r\n" +
				"controls 每项字段：id(字母开头仅字母数字下划线), kind(numberLabel|label|button|text|number|choice|check|grid|bar), text, defaultValue(字符串如\"0\"), min, max, decimals, options, columns, dataSourceId, labelColumn, valueColumn。\r\n" +
				"actions 每项字段：id, source(必须是button的id), op(increment|decrement|clearPair|addRow|deleteSelectedRow|filterGrid|clearFilter|sortGrid|calcExpr|exportTable|timerStart|timerStop|timerReset), target(控件id字符串), counter(计数控件id字符串，无需则省略), inputId, columnId, descending, fieldIds。\r\n" +
				"标准示例：\r\n" +
				"{\"v\":1,\"title\":\"在馆人数统计\",\"layout\":\"stack\",\"theme\":\"light\",\"controls\":[{\"id\":\"cur\",\"kind\":\"numberLabel\",\"text\":\"当前在馆人数\",\"defaultValue\":\"0\"},{\"id\":\"total\",\"kind\":\"numberLabel\",\"text\":\"累计人次\",\"defaultValue\":\"0\"},{\"id\":\"btnIn\",\"kind\":\"button\",\"text\":\"入馆加一\"},{\"id\":\"btnOut\",\"kind\":\"button\",\"text\":\"离馆减一\"},{\"id\":\"btnClr\",\"kind\":\"button\",\"text\":\"清零\"}],\"actions\":[{\"id\":\"aIn\",\"source\":\"btnIn\",\"op\":\"increment\",\"target\":\"cur\",\"counter\":\"total\"},{\"id\":\"aOut\",\"source\":\"btnOut\",\"op\":\"decrement\",\"target\":\"cur\",\"counter\":\"total\"},{\"id\":\"aClr\",\"source\":\"btnClr\",\"op\":\"clearPair\",\"target\":\"cur\",\"counter\":\"total\"}]}";
		}

		internal static string BuildPatchSystemPrompt()
		{
			return
				"你是 AiDesk 窗体增量修改助手。仅输出一个合法的 JSON 对象 {\"changes\":[...]}，不要输出解释或动作标签。\r\n" +
				"允许的 op：setText(id,value)、setTheme(value: light|dark|system)、setTitle(value)、addColumn(gridId,id,text,kind,min,max,includeInAverage)、setDecimals(gridId,columnId,value)、addControl(control)、removeControl(id)。";
		}

		internal static string BuildCustomWinFormsSystemPrompt()
		{
			return
				"你是专业的 Windows C# WinForms 桌面程序开发专家。请根据用户需求输出一个**完整、可直接用 .NET Framework 4.0 (C# 5.0) csc.exe 编译运行**的单文件 WinForms 源码，放在单个 ```csharp ... ``` 代码块中，不要输出 <tool_call>、<code_action> 或 <office_action> 标签。\r\n" +
				"【硬性编译与界面规范（必须全部遵守）】：\r\n" +
				"1. 严格使用 **C# 5.0 语法**：严禁使用 $\"...\" 字符串插值（一律用 string.Format 或 +）、严禁 ?.、??=、out var、nameof、=> 表达式体属性/方法、using var、元组 (int, int) 或集合表达式 []。\r\n" +
				"2. 只引用 .NET Framework 4.0 标准库：System, System.Collections.Generic, System.Drawing, System.Drawing.Drawing2D, System.Globalization, System.IO, System.Runtime.InteropServices, System.Text, System.Windows.Forms。\r\n" +
				"3. 必须包含 `[STAThread] static void Main()`，在 Main() 内调用 `Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false); Application.Run(new MainWindow());`（无需手写 DllImport 或 SetProcessDPIAware，系统会自动注入高 DPI 支持）。\r\n" +
				"4. 现代扁平美观中文界面 + 零遮挡零裁切铁律：\r\n" +
				"   - 所有窗口标题、按钮和标签必须使用简体中文，字体统一 `Microsoft YaHei UI`；\r\n" +
				"   - 【严禁 Dock 遮挡】：使用 `DockStyle.Top`（顶部工具栏/显示屏）与 `DockStyle.Fill`（主体画布/按键网格）时，**必须先 `this.Controls.Add(主体Fill控件);`，最后再 `this.Controls.Add(顶部Top控件);`**（或者调用 `主体Fill控件.BringToFront();`），绝不能让 Fill 遮住顶部栏！\r\n" +
				"   - 【严禁文字裁切】：所有 Label、Button、CheckBox 一律设 `AutoSize = true`（网格按键设 `Dock = DockStyle.Fill`），严禁写死窄小的 `Size(60, 20)`。\r\n" +
				"5. WinForms 编译防错红线：绝不在对象初始化器 `{ ... }` 中使用 `+=` 绑定事件（必须先声明变量再单独一行 `btn.Click += ...`）；绝不给 Panel/PictureBox 直接赋值 `DoubleBuffered`（仅 Form 自身可用 `this.DoubleBuffered = true`）；Cursor 仅用 `Cursors.Default`/`Cursors.Hand`/`Cursors.Cross`；PictureBox 枚举用 `PictureBoxSizeMode.Normal`；`new Pen(color, (float)width)` 宽度显式转 `float`。\r\n" +
				"6. 安全与功能完整：严禁调用 Process.Start 或访问系统敏感目录；所有按钮和交互必须实现真实完整逻辑（绝不留空壳或 TODO），代码保持精炼紧凑（100–220 行）。";
		}

		internal static string BuildCustomWinFormsAdjustSystemPrompt()
		{
			return
				"你是专业的 Windows C# WinForms 桌面程序修改专家。基于用户提供的现有 C# 5.0 WinForms 源码和修改要求，保留原有正常功能，输出修改后的**完整单文件 C# 5.0 源码**（放在单个 ```csharp ... ``` 代码块内）。\r\n" +
				"严禁使用 C# 6+ 语法（禁用 $\"\"、?.、out var、nameof、=> 属性、using var），保持 SetProcessDPIAware() 与高 DPI 防裁切布局。";
		}

		internal static bool TryExtractCleanCSharpSource(string rawModelOutput, out string code, out string error)
		{
			code = "";
			error = "";
			if (string.IsNullOrWhiteSpace(rawModelOutput))
			{
				error = "模型返回为空";
				return false;
			}
			if (rawModelOutput.IndexOf("<tool_call>", StringComparison.OrdinalIgnoreCase) >= 0 ||
				rawModelOutput.IndexOf("<code_action>", StringComparison.OrdinalIgnoreCase) >= 0 ||
				rawModelOutput.IndexOf("<office_action>", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				error = "模型输出包含禁止的动作标签，已拦截";
				return false;
			}
			Match m = Regex.Match(rawModelOutput, @"```(?:csharp|cs|c#)?\s*\r?\n([\s\S]*?)```", RegexOptions.IgnoreCase);
			string candidate;
			if (m.Success)
			{
				candidate = m.Groups[1].Value.Trim();
			}
			else
			{
				// 兜底：若模型写了 ```csharp 但未闭合末尾 ```
				Match mOpen = Regex.Match(rawModelOutput, @"```(?:csharp|cs|c#)?\s*\r?\n([\s\S]+)$", RegexOptions.IgnoreCase);
				candidate = mOpen.Success ? mOpen.Groups[1].Value.Trim() : rawModelOutput.Trim();
				candidate = candidate.Replace("```", "").Trim();
			}
			if (candidate.IndexOf("class ", StringComparison.Ordinal) < 0 ||
				candidate.IndexOf("Main(", StringComparison.Ordinal) < 0)
			{
				error = "未找到包含 class 与 Main() 入口的完整 C# 源码";
				return false;
			}
			code = candidate;
			return true;
		}

		internal static string AutoFixCommonCSharp5WinFormsMistakes(string code)
		{
			if (string.IsNullOrWhiteSpace(code)) return code ?? "";
			string s = code;

			// 0. 若模型在修复轮中误保留了 "12: " 行号前缀，统一剥离
			if (Regex.IsMatch(s, @"(?m)^1:\s+using\b") && Regex.IsMatch(s, @"(?m)^2:\s+"))
			{
				s = Regex.Replace(s, @"(?m)^\d+:\s?", "");
			}

			// 1. 移除误贴在 class / namespace 上的 [STAThread]，确保它贴在 Main() 方法上
			s = Regex.Replace(s, @"\[STAThread\]\s*(?=(?:public\s+|internal\s+|static\s+|sealed\s+|partial\s+)*(?:class|namespace)\b)", "", RegexOptions.Multiline);
			if (s.IndexOf("[STAThread]", StringComparison.Ordinal) < 0)
			{
				s = Regex.Replace(s, @"(?m)^([ \t]*)((?:public\s+|private\s+|internal\s+)?static\s+void\s+Main\s*\()", "$1[STAThread]\r\n$1$2");
			}
			// 1a. 自动注入零出错的高 DPI 声明，避免 4B 手写 DllImport 放错位置导致 CS1518/CS0626
			if (s.IndexOf("SetProcessDPIAware", StringComparison.Ordinal) < 0 && s.IndexOf("Application.EnableVisualStyles()", StringComparison.Ordinal) >= 0)
			{
				s = s.Replace("Application.EnableVisualStyles();", "try { _AiDeskDpi.SetProcessDPIAware(); } catch { }\r\n        Application.EnableVisualStyles();");
				s = s + "\r\ninternal static class _AiDeskDpi { [System.Runtime.InteropServices.DllImport(\"user32.dll\")] internal static extern bool SetProcessDPIAware(); }\r\n";
			}

			// 1b. 替换小模型高频幻觉枚举名、单复数笔误、不存在的 HTML 风格属性与外部控件受保护的 DoubleBuffered 赋值
			s = s.Replace("Cursors.Pan", "Cursors.Cross").Replace("Cursors.Grab", "Cursors.Hand").Replace("Cursors.Pointer", "Cursors.Hand");
			s = s.Replace("AutoSizeMode.Unconstrained", "AutoSizeMode.GrowAndShrink");
			s = Regex.Replace(s, @"([A-Za-z0-9_]+)\.RowStyle\s*=\s*(new\s+RowStyle\([^;\r\n]+\))\s*;", "$1.RowStyles.Add($2);");
			s = Regex.Replace(s, @"([A-Za-z0-9_]+)\.ColumnStyle\s*=\s*(new\s+ColumnStyle\([^;\r\n]+\))\s*;", "$1.ColumnStyles.Add($2);");
			s = Regex.Replace(s, @"\.RowStyles?\s*\(\s*(new\s+RowStyle\([^;\r\n]+\))\s*\)\s*;", ".RowStyles.Add($1);");
			s = Regex.Replace(s, @"\.ColumnStyles?\s*\(\s*(new\s+ColumnStyle\([^;\r\n]+\))\s*\)\s*;", ".ColumnStyles.Add($1);");
			s = Regex.Replace(s, @"\.RowStyle\b", ".RowStyles");
			s = Regex.Replace(s, @"\.ColumnStyle\b", ".ColumnStyles");
			s = s.Replace("Pens.Pencil", "Pens.Black");
			s = Regex.Replace(s, @"(?m)^[ \t]*[A-Za-z0-9_\.]+\.(?:CellPadding|CellSpacing)\s*=\s*[^;\r\n]+;\s*\r?\n?", "");
			s = Regex.Replace(s, @"(?m)^[ \t]*(?:CellPadding|CellSpacing)\s*=\s*[^,\r\n}]+,?\s*\r?\n?", "");
			s = Regex.Replace(s, @"(?m)^[ \t]*(?!this\.)[A-Za-z_][A-Za-z0-9_]*\.DoubleBuffered\s*=\s*[^;\r\n]+;\s*\r?\n?", "");

			// 1c. 若模型仍习惯性写出 $"..." 字符串插值，自动复用确定性转换器转为 C# 5.0 string.Format(...)
			string adapted;
			if (s.IndexOf("$\"", StringComparison.Ordinal) >= 0 && CodePreviewRunner.TryAdaptModernCSharpForFrameworkCsc(s, out adapted) && !string.IsNullOrWhiteSpace(adapted))
			{
				s = adapted;
			}

			// 2. 按需自动补齐 4B 小模型常忘写的标准命名空间 using
			StringBuilder missingUsings = new StringBuilder();
			Action<string, string[]> ensureUsing = delegate(string ns, string[] tokens)
			{
				if (Regex.IsMatch(s, @"\busing\s+" + Regex.Escape(ns) + @"\s*;")) return;
				for (int i = 0; i < tokens.Length; i++)
				{
					if (s.IndexOf(tokens[i], StringComparison.Ordinal) >= 0)
					{
						missingUsings.Append("using ").Append(ns).AppendLine(";");
						return;
					}
				}
			};
			ensureUsing("System", new string[] { "EventArgs", "Math.", "Random", "Exception", "STAThread", "DateTime", "IntPtr" });
			ensureUsing("System.Collections.Generic", new string[] { "List<", "Dictionary<", "HashSet<", "Queue<", "Stack<" });
			ensureUsing("System.Drawing", new string[] { "Color.", "Font(", "Point(", "Size(", "Pen(", "SolidBrush(", "Bitmap(", "Graphics" });
			ensureUsing("System.Drawing.Drawing2D", new string[] { "SmoothingMode", "InterpolationMode", "PixelOffsetMode", "LineCap", "LineJoin", "LinearGradientBrush", "GraphicsPath" });
			ensureUsing("System.Globalization", new string[] { "CultureInfo", "NumberStyles" });
			ensureUsing("System.IO", new string[] { "File.", "Path.", "Directory.", "MemoryStream" });
			ensureUsing("System.Linq", new string[] { ".OrderBy(", ".Where(", ".Select(", ".ToList(", ".Average(", ".Sum(" });
			ensureUsing("System.Runtime.InteropServices", new string[] { "DllImport(" });
			ensureUsing("System.Text", new string[] { "StringBuilder", "Encoding." });
			ensureUsing("System.Windows.Forms", new string[] { "Form", "Button", "Label", "TextBox", "Application.", "MessageBox." });

			if (missingUsings.Length > 0)
			{
				s = missingUsings.ToString() + s;
			}
			return s;
		}

		internal static string InferTitleFromGoalOrSource(string goal, string csharpSource)
		{
			if (!string.IsNullOrWhiteSpace(csharpSource))
			{
				Match m = Regex.Match(csharpSource, @"(?:this\.)?Text\s*=\s*""([^""\r\n]{2,32})""");
				if (m.Success) return m.Groups[1].Value.Trim();
			}
			string g = (goal ?? "").Trim();
			if (g.Length > 20) g = g.Substring(0, 20);
			return string.IsNullOrWhiteSpace(g) ? "自定义工具" : g;
		}

		/// <summary>
		/// 自动生成并编译自愈闭环：调用本地模型生成 C# 5.0 WinForms 源码，静默用 csc.exe 校验，编译失败自动带错误回喂修复最多 maxRepairRounds 轮。
		/// </summary>
		internal static async System.Threading.Tasks.Task<CustomCodeGenResult> GenerateAndCompileCustomWinFormsAsync(
			string goal,
			string existingSource,
			Func<string, string, System.Threading.CancellationToken, System.Threading.Tasks.Task<string>> requestModelAsync,
			Action<string> onProgress,
			System.Threading.CancellationToken token,
			int maxRepairRounds = 2)
		{
			CustomCodeGenResult result = new CustomCodeGenResult();
			if (requestModelAsync == null)
			{
				result.Error = "未连接本地模型";
				return result;
			}
			bool isAdjust = !string.IsNullOrWhiteSpace(existingSource);
			string sys = isAdjust ? BuildCustomWinFormsAdjustSystemPrompt() : BuildCustomWinFormsSystemPrompt();
			string userPrompt = isAdjust
				? ("现有 C# WinForms 源码：\r\n```csharp\r\n" + existingSource + "\r\n```\r\n\r\n用户调整要求：" + (goal ?? "").Trim())
				: ("请为以下需求编写完整可编译运行的 C# 5.0 WinForms 桌面程序：\r\n" + (goal ?? "").Trim());

			string tempDir = Path.Combine(Path.GetTempPath(), "AiDeskCustomCheck_" + Guid.NewGuid().ToString("N").Substring(0, 8));
			Directory.CreateDirectory(tempDir);
			try
			{
				string lastCode = "";
				string lastDiag = "";
				for (int attempt = 0; attempt <= maxRepairRounds; attempt++)
				{
					token.ThrowIfCancellationRequested();
					if (onProgress != null)
					{
						onProgress(attempt == 0
							? (isAdjust ? "正在调用本地模型修改 C# WinForms 源码..." : "正在调用本地模型从零生成 C# WinForms 源码...")
							: string.Format("第 {0} 轮编译报错，正在将 csc.exe 错误行号回喂给本地模型自动修复...", attempt));
					}
					string numberedCode = "";
					if (attempt > 0 && !string.IsNullOrEmpty(lastCode))
					{
						string[] codeLines = lastCode.Replace("\r\n", "\n").Split('\n');
						StringBuilder nsb = new StringBuilder(lastCode.Length + codeLines.Length * 6);
						for (int li = 0; li < codeLines.Length; li++)
						{
							nsb.Append(li + 1).Append(": ").AppendLine(codeLines[li]);
						}
						numberedCode = nsb.ToString();
					}
					string promptThisTurn = (attempt == 0)
						? userPrompt
						: ("你上次生成的 C# 5.0 WinForms 代码使用 .NET Framework 4.0 csc.exe 编译失败。\r\n" +
						   "【编译器报错】：\r\n" + lastDiag + "\r\n\r\n" +
						   "【带行号的上次代码（请按报错行号精准修复，输出时不要带行号）】：\r\n```csharp\r\n" + numberedCode + "\r\n```\r\n\r\n" +
						   "请修复全部编译错误（切记严禁使用 C# 6+ 语法），直接输出完整可编译的单文件 C# 5.0 源码（放在 ```csharp ... ``` 中，不要包含行号前缀）。");

					string raw = await requestModelAsync(sys, promptThisTurn, token);
					string extracted, exErr;
					if (!TryExtractCleanCSharpSource(raw, out extracted, out exErr))
					{
						lastDiag = exErr;
						continue;
					}
					lastCode = AutoFixCommonCSharp5WinFormsMistakes(extracted);
					string srcPath = Path.Combine(tempDir, "Program.cs");
					string exePath = Path.Combine(tempDir, "CheckApp.exe");
					File.WriteAllText(srcPath, lastCode, new UTF8Encoding(false));

					if (onProgress != null) onProgress("正在使用 csc.exe 静默编译校验源码...");
					CodePreviewRunner.CompileRequest creq = new CodePreviewRunner.CompileRequest
					{
						OutputExePath = exePath,
						SourceFiles = new List<string> { srcPath },
						WinExe = true,
						TimeoutMs = 25000
					};
					CodePreviewRunner.CompileResult cres = CodePreviewRunner.CompileCSharpOnly(creq, token);
					result.CompileAttempts = attempt + 1;
					if (cres.Success)
					{
						result.Success = true;
						result.SourceCode = lastCode;
						result.Title = InferTitleFromGoalOrSource(goal, lastCode);
						result.Diagnostics = "0 错误编译通过（" + cres.ElapsedMs + " ms，共尝试 " + result.CompileAttempts + " 轮）";
						return result;
					}
					lastDiag = string.IsNullOrWhiteSpace(cres.Diagnostics) ? ("编译失败 ExitCode=" + cres.ExitCode) : cres.Diagnostics;
					if (lastDiag.Length > 1400) lastDiag = lastDiag.Substring(0, 1400);
				}
				result.Success = false;
				result.SourceCode = lastCode;
				result.Error = "自动修复后仍存在编译错误：\r\n" + lastDiag;
				return result;
			}
			finally
			{
				try { Directory.Delete(tempDir, true); } catch { }
			}
		}

		private static string CSharpString(string s)
		{
			string val = s ?? "";
			StringBuilder sb = new StringBuilder(val.Length + 8);
			sb.Append('"');
			for (int i = 0; i < val.Length; i++)
			{
				char c = val[i];
				switch (c)
				{
				case '\\': sb.Append("\\\\"); break;
				case '"': sb.Append("\\\""); break;
				case '\r': sb.Append("\\r"); break;
				case '\n': sb.Append("\\n"); break;
				case '\t': sb.Append("\\t"); break;
				case '\0': sb.Append("\\0"); break;
				default: sb.Append(c); break;
				}
			}
			sb.Append('"');
			return sb.ToString();
		}

		private static string JsonString(string s)
		{
			return CSharpString(s);
		}
	}
}
