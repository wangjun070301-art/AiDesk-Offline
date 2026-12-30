using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace AiDesk
{
	/// <summary>
	/// 独立可编译的 WinForms 窗体规格与运行库（v4.6.0）。
	/// 主程序临时交互窗与导出的独立 EXE 共用同一份源码，零第三方依赖，严格兼容 .NET Framework 4.0 / C# 5.0。
	/// </summary>
	internal sealed class FormSpec
	{
		public int Version = 1;
		public string Title = "";
		public string Layout = "stack"; // stack | split | tabs
		public string Theme = "light";  // system | light | dark
		public List<ControlSpec> Controls = new List<ControlSpec>();
		public List<ActionSpec> Actions = new List<ActionSpec>();

		public FormSpec Clone()
		{
			FormSpec copy = new FormSpec
			{
				Version = Version,
				Title = Title ?? "",
				Layout = Layout ?? "stack",
				Theme = Theme ?? "light"
			};
			if (Controls != null)
			{
				for (int i = 0; i < Controls.Count; i++)
				{
					copy.Controls.Add(Controls[i].Clone());
				}
			}
			if (Actions != null)
			{
				for (int i = 0; i < Actions.Count; i++)
				{
					copy.Actions.Add(Actions[i].Clone());
				}
			}
			return copy;
		}
	}

	internal sealed class ControlSpec
	{
		public string Id = "";
		public string Kind = ""; // numberLabel | label | button | text | number | choice | check | grid | bar
		public string Text = "";
		public string Placeholder = "";
		public string DefaultValue = "";
		public string Page = ""; // 用于 tabs 布局分组
		public bool HasMin;
		public decimal MinValue;
		public bool HasMax;
		public decimal MaxValue;
		public int Decimals;
		public List<string> Options = new List<string>();
		public List<ColumnSpec> Columns = new List<ColumnSpec>();
		public string DataSourceId = ""; // bar 图表绑定的 grid ID
		public string LabelColumn = "";  // bar 图表分类列 ID
		public string ValueColumn = "";  // bar 图表数值列 ID

		public ControlSpec Clone()
		{
			ControlSpec c = new ControlSpec
			{
				Id = Id ?? "",
				Kind = Kind ?? "",
				Text = Text ?? "",
				Placeholder = Placeholder ?? "",
				DefaultValue = DefaultValue ?? "",
				Page = Page ?? "",
				HasMin = HasMin,
				MinValue = MinValue,
				HasMax = HasMax,
				MaxValue = MaxValue,
				Decimals = Decimals,
				DataSourceId = DataSourceId ?? "",
				LabelColumn = LabelColumn ?? "",
				ValueColumn = ValueColumn ?? ""
			};
			if (Options != null)
			{
				for (int i = 0; i < Options.Count; i++) c.Options.Add(Options[i]);
			}
			if (Columns != null)
			{
				for (int i = 0; i < Columns.Count; i++) c.Columns.Add(Columns[i].Clone());
			}
			return c;
		}
	}

	internal sealed class ColumnSpec
	{
		public string Id = "";
		public string Text = "";
		public string Kind = "text"; // text | number | average
		public bool HasMin;
		public decimal MinValue;
		public bool HasMax;
		public decimal MaxValue;
		public int Decimals = 1;
		public List<string> SourceColumns = new List<string>(); // average 列参与计算的源列 ID

		public ColumnSpec Clone()
		{
			ColumnSpec col = new ColumnSpec
			{
				Id = Id ?? "",
				Text = Text ?? "",
				Kind = Kind ?? "text",
				HasMin = HasMin,
				MinValue = MinValue,
				HasMax = HasMax,
				MaxValue = MaxValue,
				Decimals = Decimals
			};
			if (SourceColumns != null)
			{
				for (int i = 0; i < SourceColumns.Count; i++) col.SourceColumns.Add(SourceColumns[i]);
			}
			return col;
		}
	}

	internal sealed class ActionSpec
	{
		public string Id = "";
		public string Source = "";   // 触发按钮 ID
		public string Op = "";       // increment | decrement | clearPair | addRow | deleteSelectedRow | filterGrid | clearFilter | sortGrid | calcExpr | exportTable | hostAction | timerStart | timerStop | timerReset
		public string Target = "";   // 目标控件 ID
		public string Counter = "";  // 计数控件 ID
		public string InputId = "";  // 输入框 ID（筛选/公式）
		public string ColumnId = ""; // 排序列 ID
		public bool Descending;
		public string HostActionId = "";
		public List<string> FieldIds = new List<string>(); // addRow 时按顺序映射的输入控件 ID

		public ActionSpec Clone()
		{
			ActionSpec a = new ActionSpec
			{
				Id = Id ?? "",
				Source = Source ?? "",
				Op = Op ?? "",
				Target = Target ?? "",
				Counter = Counter ?? "",
				InputId = InputId ?? "",
				ColumnId = ColumnId ?? "",
				Descending = Descending,
				HostActionId = HostActionId ?? ""
			};
			if (FieldIds != null)
			{
				for (int i = 0; i < FieldIds.Count; i++) a.FieldIds.Add(FieldIds[i]);
			}
			return a;
		}
	}

	internal sealed class GridRow
	{
		public string RowId = "";
		public Dictionary<string, string> Cells = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		public GridRow Clone()
		{
			GridRow r = new GridRow { RowId = RowId ?? "" };
			foreach (KeyValuePair<string, string> kv in Cells)
			{
				r.Cells[kv.Key] = kv.Value;
			}
			return r;
		}
	}

	internal sealed class FormState
	{
		public Dictionary<string, decimal> Numbers = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, string> Texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, bool> Checks = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, List<GridRow>> Grids = new Dictionary<string, List<GridRow>>(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, string> GridFilters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, string> GridSortColumns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, bool> GridSortDesc = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, string> SelectedRowIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, string> FieldErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, bool> TimerRunning = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
		public int NextRowSeq = 1;
		public string LastStatus = "";

		public static FormState CreateInitial(FormSpec spec)
		{
			FormState st = new FormState();
			if (spec == null || spec.Controls == null) return st;
			for (int i = 0; i < spec.Controls.Count; i++)
			{
				ControlSpec c = spec.Controls[i];
				if (c == null || string.IsNullOrEmpty(c.Id)) continue;
				string kind = (c.Kind ?? "").ToLowerInvariant();
				if (kind == "numberlabel")
				{
					decimal d = 0m;
					if (!string.IsNullOrEmpty(c.DefaultValue))
					{
						decimal.TryParse(c.DefaultValue, NumberStyles.Any, CultureInfo.InvariantCulture, out d);
					}
					st.Numbers[c.Id] = d;
				}
				else if (kind == "text" || kind == "number" || kind == "choice")
				{
					st.Texts[c.Id] = c.DefaultValue ?? "";
				}
				else if (kind == "check")
				{
					st.Checks[c.Id] = string.Equals(c.DefaultValue, "true", StringComparison.OrdinalIgnoreCase);
				}
				else if (kind == "grid")
				{
					st.Grids[c.Id] = new List<GridRow>();
				}
			}
			return st;
		}

		public FormState Clone()
		{
			FormState st = new FormState
			{
				NextRowSeq = NextRowSeq,
				LastStatus = LastStatus ?? ""
			};
			foreach (KeyValuePair<string, decimal> kv in Numbers) st.Numbers[kv.Key] = kv.Value;
			foreach (KeyValuePair<string, string> kv in Texts) st.Texts[kv.Key] = kv.Value;
			foreach (KeyValuePair<string, bool> kv in Checks) st.Checks[kv.Key] = kv.Value;
			foreach (KeyValuePair<string, string> kv in GridFilters) st.GridFilters[kv.Key] = kv.Value;
			foreach (KeyValuePair<string, string> kv in GridSortColumns) st.GridSortColumns[kv.Key] = kv.Value;
			foreach (KeyValuePair<string, bool> kv in GridSortDesc) st.GridSortDesc[kv.Key] = kv.Value;
			foreach (KeyValuePair<string, string> kv in SelectedRowIds) st.SelectedRowIds[kv.Key] = kv.Value;
			foreach (KeyValuePair<string, string> kv in FieldErrors) st.FieldErrors[kv.Key] = kv.Value;
			foreach (KeyValuePair<string, bool> kv in TimerRunning) st.TimerRunning[kv.Key] = kv.Value;
			foreach (KeyValuePair<string, List<GridRow>> kv in Grids)
			{
				List<GridRow> rows = new List<GridRow>();
				if (kv.Value != null)
				{
					for (int i = 0; i < kv.Value.Count; i++) rows.Add(kv.Value[i].Clone());
				}
				st.Grids[kv.Key] = rows;
			}
			return st;
		}

		/// <summary>
		/// 规格变更后按控件 ID 和列 ID 迁移已有数据，确保多轮修改不丢用户输入与表格行。
		/// </summary>
		public void MigrateToSpec(FormSpec newSpec)
		{
			if (newSpec == null || newSpec.Controls == null) return;
			for (int i = 0; i < newSpec.Controls.Count; i++)
			{
				ControlSpec c = newSpec.Controls[i];
				if (c == null || string.IsNullOrEmpty(c.Id)) continue;
				string kind = (c.Kind ?? "").ToLowerInvariant();
				if (kind == "numberlabel" && !Numbers.ContainsKey(c.Id))
				{
					decimal d = 0m;
					if (!string.IsNullOrEmpty(c.DefaultValue))
					{
						decimal.TryParse(c.DefaultValue, NumberStyles.Any, CultureInfo.InvariantCulture, out d);
					}
					Numbers[c.Id] = d;
				}
				else if ((kind == "text" || kind == "number" || kind == "choice") && !Texts.ContainsKey(c.Id))
				{
					Texts[c.Id] = c.DefaultValue ?? "";
				}
				else if (kind == "check" && !Checks.ContainsKey(c.Id))
				{
					Checks[c.Id] = string.Equals(c.DefaultValue, "true", StringComparison.OrdinalIgnoreCase);
				}
				else if (kind == "grid")
				{
					if (!Grids.ContainsKey(c.Id))
					{
						Grids[c.Id] = new List<GridRow>();
					}
					// 新列在旧行中保留为空（显示“待补”），旧列数据按列 ID 完整保留
				}
			}
		}
	}

	internal static class FormRuntime
	{
		[DllImport("user32.dll")]
		private static extern bool SetProcessDPIAware();

		public static void EnableHighDpi()
		{
			try { SetProcessDPIAware(); } catch { }
		}

		internal static ControlSpec FindControl(FormSpec spec, string id)
		{
			if (spec == null || spec.Controls == null || string.IsNullOrEmpty(id)) return null;
			for (int i = 0; i < spec.Controls.Count; i++)
			{
				if (string.Equals(spec.Controls[i].Id, id, StringComparison.OrdinalIgnoreCase))
				{
					return spec.Controls[i];
				}
			}
			return null;
		}

		internal static ActionSpec FindAction(FormSpec spec, string actionId)
		{
			if (spec == null || spec.Actions == null || string.IsNullOrEmpty(actionId)) return null;
			for (int i = 0; i < spec.Actions.Count; i++)
			{
				if (string.Equals(spec.Actions[i].Id, actionId, StringComparison.OrdinalIgnoreCase))
				{
					return spec.Actions[i];
				}
			}
			return null;
		}

		internal static bool TryComputeColumnValue(ColumnSpec col, GridRow row, out decimal value)
		{
			value = 0m;
			if (col == null || row == null) return false;
			if (string.Equals(col.Kind, "average", StringComparison.OrdinalIgnoreCase))
			{
				if (col.SourceColumns == null || col.SourceColumns.Count == 0) return false;
				decimal sum = 0m;
				for (int i = 0; i < col.SourceColumns.Count; i++)
				{
					string raw;
					if (!row.Cells.TryGetValue(col.SourceColumns[i], out raw) || string.IsNullOrWhiteSpace(raw))
					{
						return false; // 空值不按 0 处理，显示“待补”
					}
					decimal v;
					if (!decimal.TryParse(raw.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out v))
					{
						return false;
					}
					sum += v;
				}
				value = sum / col.SourceColumns.Count;
				return true;
			}
			string cell;
			if (row.Cells.TryGetValue(col.Id, out cell) && !string.IsNullOrWhiteSpace(cell))
			{
				return decimal.TryParse(cell.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out value);
			}
			return false;
		}

		internal static string FormatColumnDisplay(ColumnSpec col, GridRow row)
		{
			if (col == null || row == null) return "";
			if (string.Equals(col.Kind, "average", StringComparison.OrdinalIgnoreCase))
			{
				decimal avg;
				if (!TryComputeColumnValue(col, row, out avg))
				{
					return "待补";
				}
				int dec = Math.Max(0, Math.Min(4, col.Decimals));
				decimal rounded = Math.Round(avg, dec, MidpointRounding.AwayFromZero);
				return rounded.ToString("F" + dec.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
			}
			string raw;
			if (!row.Cells.TryGetValue(col.Id, out raw) || string.IsNullOrWhiteSpace(raw))
			{
				return string.Equals(col.Kind, "number", StringComparison.OrdinalIgnoreCase) ? "待补" : "";
			}
			return raw;
		}

		internal static List<GridRow> GetVisibleGridRows(ControlSpec gridSpec, FormState state)
		{
			List<GridRow> result = new List<GridRow>();
			if (gridSpec == null || state == null) return result;
			List<GridRow> all;
			if (!state.Grids.TryGetValue(gridSpec.Id, out all) || all == null) return result;

			string filter = "";
			state.GridFilters.TryGetValue(gridSpec.Id, out filter);
			filter = (filter ?? "").Trim();

			for (int i = 0; i < all.Count; i++)
			{
				GridRow r = all[i];
				if (string.IsNullOrEmpty(filter))
				{
					result.Add(r);
				}
				else
				{
					bool hit = false;
					for (int c = 0; c < gridSpec.Columns.Count; c++)
					{
						string disp = FormatColumnDisplay(gridSpec.Columns[c], r);
						if (disp.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
						{
							hit = true;
							break;
						}
					}
					if (hit) result.Add(r);
				}
			}

			string sortColId = "";
			if (state.GridSortColumns.TryGetValue(gridSpec.Id, out sortColId) && !string.IsNullOrEmpty(sortColId))
			{
				ColumnSpec sortCol = null;
				for (int c = 0; c < gridSpec.Columns.Count; c++)
				{
					if (string.Equals(gridSpec.Columns[c].Id, sortColId, StringComparison.OrdinalIgnoreCase))
					{
						sortCol = gridSpec.Columns[c];
						break;
					}
				}
				if (sortCol != null)
				{
					bool desc = false;
					state.GridSortDesc.TryGetValue(gridSpec.Id, out desc);
					bool isNumeric = string.Equals(sortCol.Kind, "number", StringComparison.OrdinalIgnoreCase) ||
						string.Equals(sortCol.Kind, "average", StringComparison.OrdinalIgnoreCase);

					result.Sort(delegate(GridRow a, GridRow b)
					{
						if (isNumeric)
						{
							decimal va, vb;
							bool ha = TryComputeColumnValue(sortCol, a, out va);
							bool hb = TryComputeColumnValue(sortCol, b, out vb);
							if (!ha && !hb) return string.Compare(a.RowId, b.RowId, StringComparison.Ordinal);
							if (!ha) return 1;  // “待补”空值始终排在有效排名之后
							if (!hb) return -1;
							int cmp = va.CompareTo(vb);
							if (cmp == 0) return string.Compare(a.RowId, b.RowId, StringComparison.Ordinal);
							return desc ? -cmp : cmp;
						}
						string sa = FormatColumnDisplay(sortCol, a);
						string sb = FormatColumnDisplay(sortCol, b);
						int scmp = string.Compare(sa, sb, StringComparison.CurrentCultureIgnoreCase);
						return desc ? -scmp : scmp;
					});
				}
			}
			return result;
		}

		/// <summary>
		/// 事务性执行单条内置动作：先完整校验输入与边界，失败时原状态保持不变。
		/// </summary>
		internal static bool TryApplyAction(FormSpec spec, FormState state, string actionId, out string error)
		{
			error = "";
			if (spec == null || state == null)
			{
				error = "ERR_NULL_STATE: 窗体规格或状态为空";
				return false;
			}
			ActionSpec action = FindAction(spec, actionId);
			if (action == null)
			{
				error = "ERR_UNKNOWN_ACTION: 未找到动作 " + (actionId ?? "");
				return false;
			}

			state.FieldErrors.Clear();
			string op = (action.Op ?? "").Trim().ToLowerInvariant();
			if (op == "increment" || op == "decrement")
			{
				ControlSpec targetCtrl = FindControl(spec, action.Target);
				if (targetCtrl == null)
				{
					error = "ERR_MISSING_TARGET: 目标控件不存在 " + action.Target;
					return false;
				}
				decimal cur = 0m;
				state.Numbers.TryGetValue(targetCtrl.Id, out cur);
				decimal next = (op == "increment") ? (cur + 1m) : (cur - 1m);
				if (targetCtrl.HasMin && next < targetCtrl.MinValue)
				{
					error = "ERR_RANGE_MIN: 不能小于 " + targetCtrl.MinValue.ToString(CultureInfo.InvariantCulture);
					state.FieldErrors[targetCtrl.Id] = error;
					return false;
				}
				if (targetCtrl.HasMax && next > targetCtrl.MaxValue)
				{
					error = "ERR_RANGE_MAX: 不能大于 " + targetCtrl.MaxValue.ToString(CultureInfo.InvariantCulture);
					state.FieldErrors[targetCtrl.Id] = error;
					return false;
				}
				state.Numbers[targetCtrl.Id] = next;
				if (!string.IsNullOrEmpty(action.Counter))
				{
					ControlSpec cntCtrl = FindControl(spec, action.Counter);
					if (cntCtrl != null)
					{
						decimal cval = 0m;
						state.Numbers.TryGetValue(cntCtrl.Id, out cval);
						state.Numbers[cntCtrl.Id] = cval + 1m;
					}
				}
				state.LastStatus = "已执行：" + action.Id;
				return true;
			}
			if (op == "clearpair")
			{
				ControlSpec targetCtrl = FindControl(spec, action.Target);
				if (targetCtrl == null)
				{
					error = "ERR_MISSING_TARGET: 目标控件不存在 " + action.Target;
					return false;
				}
				state.Numbers[targetCtrl.Id] = 0m;
				if (!string.IsNullOrEmpty(action.Counter))
				{
					ControlSpec cntCtrl = FindControl(spec, action.Counter);
					if (cntCtrl != null)
					{
						state.Numbers[cntCtrl.Id] = 0m;
					}
				}
				state.LastStatus = "已清零";
				return true;
			}
			if (op == "addrow")
			{
				ControlSpec gridCtrl = FindControl(spec, action.Target);
				if (gridCtrl == null || !string.Equals(gridCtrl.Kind, "grid", StringComparison.OrdinalIgnoreCase))
				{
					error = "ERR_MISSING_GRID: 表格控件不存在 " + action.Target;
					return false;
				}
				// 预校验所有可编辑列对应的输入值
				Dictionary<string, string> pendingCells = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
				List<ColumnSpec> editableCols = new List<ColumnSpec>();
				for (int i = 0; i < gridCtrl.Columns.Count; i++)
				{
					if (!string.Equals(gridCtrl.Columns[i].Kind, "average", StringComparison.OrdinalIgnoreCase))
					{
						editableCols.Add(gridCtrl.Columns[i]);
					}
				}
				for (int i = 0; i < editableCols.Count; i++)
				{
					ColumnSpec col = editableCols[i];
					string fieldId = (action.FieldIds != null && i < action.FieldIds.Count) ? action.FieldIds[i] : ("in_" + col.Id);
					string val = "";
					state.Texts.TryGetValue(fieldId, out val);
					val = (val ?? "").Trim();
					if (string.Equals(col.Kind, "number", StringComparison.OrdinalIgnoreCase))
					{
						if (!string.IsNullOrEmpty(val))
						{
							decimal num;
							if (!decimal.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out num))
							{
								error = string.Format("“{0}”必须输入有效数字", col.Text);
								state.FieldErrors[fieldId] = error;
								return false;
							}
							if (col.HasMin && num < col.MinValue)
							{
								error = string.Format("“{0}”不能小于 {1}", col.Text, col.MinValue);
								state.FieldErrors[fieldId] = error;
								return false;
							}
							if (col.HasMax && num > col.MaxValue)
							{
								error = string.Format("“{0}”不能大于 {1}", col.Text, col.MaxValue);
								state.FieldErrors[fieldId] = error;
								return false;
							}
							val = num.ToString(CultureInfo.InvariantCulture);
						}
					}
					else if (i == 0 && string.IsNullOrEmpty(val))
					{
						error = string.Format("请先填写“{0}”", col.Text);
						state.FieldErrors[fieldId] = error;
						return false;
					}
					pendingCells[col.Id] = val;
				}
				List<GridRow> rows;
				if (!state.Grids.TryGetValue(gridCtrl.Id, out rows))
				{
					rows = new List<GridRow>();
					state.Grids[gridCtrl.Id] = rows;
				}
				GridRow nr = new GridRow
				{
					RowId = "row_" + (state.NextRowSeq++).ToString(CultureInfo.InvariantCulture),
					Cells = pendingCells
				};
				rows.Add(nr);
				// 清空输入栏方便录入下一条
				for (int i = 0; i < editableCols.Count; i++)
				{
					string fieldId = (action.FieldIds != null && i < action.FieldIds.Count) ? action.FieldIds[i] : ("in_" + editableCols[i].Id);
					if (state.Texts.ContainsKey(fieldId)) state.Texts[fieldId] = "";
				}
				state.LastStatus = "已添加第 " + rows.Count.ToString(CultureInfo.InvariantCulture) + " 条记录";
				return true;
			}
			if (op == "deleteselectedrow")
			{
				ControlSpec gridCtrl = FindControl(spec, action.Target);
				if (gridCtrl == null)
				{
					error = "ERR_MISSING_GRID: 表格控件不存在";
					return false;
				}
				string selId;
				if (!state.SelectedRowIds.TryGetValue(gridCtrl.Id, out selId) || string.IsNullOrEmpty(selId))
				{
					error = "请先选中要删除的一行";
					return false;
				}
				List<GridRow> rows;
				if (state.Grids.TryGetValue(gridCtrl.Id, out rows))
				{
					for (int i = 0; i < rows.Count; i++)
					{
						if (string.Equals(rows[i].RowId, selId, StringComparison.Ordinal))
						{
							rows.RemoveAt(i);
							state.SelectedRowIds[gridCtrl.Id] = "";
							state.LastStatus = "已删除选中记录";
							return true;
						}
					}
				}
				error = "未找到选中的记录";
				return false;
			}
			if (op == "filtergrid")
			{
				ControlSpec gridCtrl = FindControl(spec, action.Target);
				if (gridCtrl == null) { error = "ERR_MISSING_GRID"; return false; }
				string q = "";
				if (!string.IsNullOrEmpty(action.InputId)) state.Texts.TryGetValue(action.InputId, out q);
				state.GridFilters[gridCtrl.Id] = (q ?? "").Trim();
				state.LastStatus = string.IsNullOrEmpty(state.GridFilters[gridCtrl.Id]) ? "已显示全部记录" : ("已按“" + state.GridFilters[gridCtrl.Id] + "”筛选");
				return true;
			}
			if (op == "clearfilter")
			{
				ControlSpec gridCtrl = FindControl(spec, action.Target);
				if (gridCtrl == null) { error = "ERR_MISSING_GRID"; return false; }
				state.GridFilters[gridCtrl.Id] = "";
				if (!string.IsNullOrEmpty(action.InputId)) state.Texts[action.InputId] = "";
				state.LastStatus = "已清除筛选";
				return true;
			}
			if (op == "sortgrid")
			{
				ControlSpec gridCtrl = FindControl(spec, action.Target);
				if (gridCtrl == null) { error = "ERR_MISSING_GRID"; return false; }
				state.GridSortColumns[gridCtrl.Id] = action.ColumnId ?? "";
				state.GridSortDesc[gridCtrl.Id] = action.Descending;
				state.LastStatus = action.Descending ? "已降序排列" : "已升序排列";
				return true;
			}
			if (op == "calcexpr")
			{
				ControlSpec targetCtrl = FindControl(spec, action.Target);
				if (targetCtrl == null) { error = "ERR_MISSING_TARGET"; return false; }
				string expr = "";
				if (!string.IsNullOrEmpty(action.InputId)) state.Texts.TryGetValue(action.InputId, out expr);
				decimal ans;
				string evalErr;
				if (!TryEvaluateSafeArithmetic(expr, out ans, out evalErr))
				{
					error = evalErr;
					if (!string.IsNullOrEmpty(action.InputId)) state.FieldErrors[action.InputId] = evalErr;
					return false;
				}
				state.Numbers[targetCtrl.Id] = Math.Round(ans, 6, MidpointRounding.AwayFromZero);
				if (!string.IsNullOrEmpty(action.Counter))
				{
					decimal cval = 0m;
					state.Numbers.TryGetValue(action.Counter, out cval);
					state.Numbers[action.Counter] = cval + 1m;
				}
				state.LastStatus = "计算完成";
				return true;
			}
			if (op == "timerstart")
			{
				state.TimerRunning[action.Target ?? ""] = true;
				state.LastStatus = "计时已开始";
				return true;
			}
			if (op == "timerstop")
			{
				state.TimerRunning[action.Target ?? ""] = false;
				state.LastStatus = "计时已暂停";
				return true;
			}
			if (op == "timerreset")
			{
				state.TimerRunning[action.Target ?? ""] = false;
				ControlSpec targetCtrl = FindControl(spec, action.Target);
				if (targetCtrl != null)
				{
					decimal defVal = 0m;
					if (!string.IsNullOrEmpty(targetCtrl.DefaultValue))
					{
						decimal.TryParse(targetCtrl.DefaultValue, NumberStyles.Any, CultureInfo.InvariantCulture, out defVal);
					}
					state.Numbers[targetCtrl.Id] = defVal;
				}
				state.LastStatus = "计时已重置";
				return true;
			}
			error = "ERR_UNSUPPORTED_OP: 不支持的动作类型 " + op;
			return false;
		}

		/// <summary>
		/// 仅允许数字、小数点、括号与 + - * / 的白名单递归下降算术求值器（绝不执行任意代码）。
		/// </summary>
		internal static bool TryEvaluateSafeArithmetic(string expr, out decimal result, out string error)
		{
			result = 0m;
			error = "";
			string s = (expr ?? "").Replace(" ", "").Replace("×", "*").Replace("÷", "/").Replace("（", "(").Replace("）", ")");
			if (string.IsNullOrEmpty(s) || s.Length > 120)
			{
				error = "请输入 1–120 字以内的四则算式（如 (12+8)*3.5）";
				return false;
			}
			for (int i = 0; i < s.Length; i++)
			{
				char ch = s[i];
				if (!((ch >= '0' && ch <= '9') || ch == '.' || ch == '+' || ch == '-' || ch == '*' || ch == '/' || ch == '(' || ch == ')'))
				{
					error = "算式包含不支持的字符：" + ch;
					return false;
				}
			}
			int pos = 0;
			try
			{
				result = ParseAddSub(s, ref pos);
				if (pos != s.Length)
				{
					error = "算式括号或运算符不完整";
					return false;
				}
				return true;
			}
			catch (DivideByZeroException)
			{
				error = "除数不能为 0";
				return false;
			}
			catch (OverflowException)
			{
				error = "数值超出范围";
				return false;
			}
			catch (Exception ex)
			{
				error = "算式格式有误：" + ex.Message;
				return false;
			}
		}

		private static decimal ParseAddSub(string s, ref int pos)
		{
			decimal left = ParseMulDiv(s, ref pos);
			while (pos < s.Length && (s[pos] == '+' || s[pos] == '-'))
			{
				char op = s[pos++];
				decimal right = ParseMulDiv(s, ref pos);
				left = (op == '+') ? (left + right) : (left - right);
			}
			return left;
		}

		private static decimal ParseMulDiv(string s, ref int pos)
		{
			decimal left = ParseUnary(s, ref pos);
			while (pos < s.Length && (s[pos] == '*' || s[pos] == '/'))
			{
				char op = s[pos++];
				decimal right = ParseUnary(s, ref pos);
				if (op == '/')
				{
					if (right == 0m) throw new DivideByZeroException();
					left = left / right;
				}
				else
				{
					left = left * right;
				}
			}
			return left;
		}

		private static decimal ParseUnary(string s, ref int pos)
		{
			if (pos < s.Length && (s[pos] == '+' || s[pos] == '-'))
			{
				char op = s[pos++];
				decimal v = ParseUnary(s, ref pos);
				return (op == '-') ? -v : v;
			}
			if (pos < s.Length && s[pos] == '(')
			{
				pos++;
				decimal inner = ParseAddSub(s, ref pos);
				if (pos >= s.Length || s[pos] != ')') throw new InvalidOperationException("缺少右括号");
				pos++;
				return inner;
			}
			int start = pos;
			while (pos < s.Length && ((s[pos] >= '0' && s[pos] <= '9') || s[pos] == '.')) pos++;
			if (pos == start) throw new InvalidOperationException("缺少数字");
			decimal num;
			if (!decimal.TryParse(s.Substring(start, pos - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out num))
			{
				throw new InvalidOperationException("数字格式无效");
			}
			return num;
		}

		internal static string ExportGridToCsv(ControlSpec gridSpec, FormState state)
		{
			if (gridSpec == null || state == null) return "";
			StringBuilder sb = new StringBuilder();
			for (int c = 0; c < gridSpec.Columns.Count; c++)
			{
				if (c > 0) sb.Append(',');
				sb.Append(CsvEscape(gridSpec.Columns[c].Text));
			}
			sb.AppendLine();
			List<GridRow> rows = GetVisibleGridRows(gridSpec, state);
			for (int r = 0; r < rows.Count; r++)
			{
				for (int c = 0; c < gridSpec.Columns.Count; c++)
				{
					if (c > 0) sb.Append(',');
					sb.Append(CsvEscape(FormatColumnDisplay(gridSpec.Columns[c], rows[r])));
				}
				sb.AppendLine();
			}
			return sb.ToString();
		}

		private static string CsvEscape(string s)
		{
			string val = s ?? "";
			if (val.StartsWith("=") || val.StartsWith("+") || val.StartsWith("-") || val.StartsWith("@"))
			{
				val = "'" + val;
			}
			if (val.IndexOf(',') >= 0 || val.IndexOf('"') >= 0 || val.IndexOf('\n') >= 0 || val.IndexOf('\r') >= 0)
			{
				return "\"" + val.Replace("\"", "\"\"") + "\"";
			}
			return val;
		}

		private sealed class Palette
		{
			public Color Bg;
			public Color Card;
			public Color Text;
			public Color SubText;
			public Color Accent;
			public Color AccentText;
			public Color SecondaryBtn;
			public Color Border;
			public Color InputBg;
			public Color GridAlt;
			public Color Danger;
		}

		private static Palette GetPalette(string theme)
		{
			string t = (theme ?? "light").Trim().ToLowerInvariant();
			if (t == "dark")
			{
				return new Palette
				{
					Bg = Color.FromArgb(24, 28, 36),
					Card = Color.FromArgb(34, 40, 52),
					Text = Color.FromArgb(236, 240, 248),
					SubText = Color.FromArgb(164, 176, 196),
					Accent = Color.FromArgb(20, 148, 136),
					AccentText = Color.White,
					SecondaryBtn = Color.FromArgb(52, 60, 76),
					Border = Color.FromArgb(64, 74, 92),
					InputBg = Color.FromArgb(20, 24, 31),
					GridAlt = Color.FromArgb(30, 35, 46),
					Danger = Color.FromArgb(248, 113, 113)
				};
			}
			return new Palette
			{
				Bg = Color.FromArgb(246, 248, 251),
				Card = Color.White,
				Text = Color.FromArgb(24, 32, 46),
				SubText = Color.FromArgb(100, 116, 139),
				Accent = Color.FromArgb(15, 118, 110),
				AccentText = Color.White,
				SecondaryBtn = Color.FromArgb(232, 238, 245),
				Border = Color.FromArgb(216, 224, 234),
				InputBg = Color.White,
				GridAlt = Color.FromArgb(248, 250, 252),
				Danger = Color.FromArgb(220, 38, 38)
			};
		}

		/// <summary>
		/// 根据 FormSpec + FormState 构建现代扁平化 WinForms 可交互视图（v4.6.1 全量高 DPI 缩放 + 紧凑多列网格 + 零文字裁切）。
		/// 事件仅按 ID 绑定一次；数值与表格变更只刷新控件显示，不重建控件也不重复绑定事件。
		/// </summary>
		internal static Control BuildView(FormSpec spec, FormState state, Action<string> requestHostAction)
		{
			if (spec == null) throw new ArgumentNullException("spec");
			if (state == null) state = FormState.CreateInitial(spec);
			Palette pal = GetPalette(spec.Theme);

			float dpiScale = 1f;
			try
			{
				using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
				{
					dpiScale = Math.Max(1f, g.DpiX / 96f);
				}
			}
			catch { }
			Func<int, int> S = delegate(int px) { return (int)Math.Round(px * dpiScale); };

			Panel root = new Panel
			{
				Dock = DockStyle.Fill,
				BackColor = pal.Bg,
				Padding = new Padding(S(14), S(10), S(14), S(10)),
				AutoScroll = true
			};

			Font titleFont = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
			Font bodyFont = new Font("Microsoft YaHei UI", 9.5f);
			Font boldFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
			Font numFont = new Font("Microsoft YaHei UI", 20f, FontStyle.Bold);
			Font smallFont = new Font("Microsoft YaHei UI", 8.5f);

			Dictionary<string, Label> numberLabels = new Dictionary<string, Label>(StringComparer.OrdinalIgnoreCase);
			Dictionary<string, TextBox> textBoxes = new Dictionary<string, TextBox>(StringComparer.OrdinalIgnoreCase);
			Dictionary<string, ComboBox> comboBoxes = new Dictionary<string, ComboBox>(StringComparer.OrdinalIgnoreCase);
			Dictionary<string, CheckBox> checkBoxes = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);
			Dictionary<string, DataGridView> gridViews = new Dictionary<string, DataGridView>(StringComparer.OrdinalIgnoreCase);
			Dictionary<string, Panel> chartPanels = new Dictionary<string, Panel>(StringComparer.OrdinalIgnoreCase);
			Dictionary<string, Label> errorLabels = new Dictionary<string, Label>(StringComparer.OrdinalIgnoreCase);

			Label statusLabel = new Label
			{
				Text = string.IsNullOrEmpty(state.LastStatus) ? "就绪" : state.LastStatus,
				ForeColor = pal.SubText,
				Font = smallFont,
				Dock = DockStyle.Bottom,
				Height = S(26),
				TextAlign = ContentAlignment.MiddleLeft
			};

			bool syncingUi = false;

			Action refreshAll = delegate
			{
				syncingUi = true;
				try
				{
					foreach (KeyValuePair<string, Label> kv in numberLabels)
					{
						decimal v = 0m;
						state.Numbers.TryGetValue(kv.Key, out v);
						ControlSpec cs = FindControl(spec, kv.Key);
						int dec = (cs != null && cs.Decimals > 0) ? Math.Min(4, cs.Decimals) : 0;
						kv.Value.Text = (dec > 0)
							? Math.Round(v, dec, MidpointRounding.AwayFromZero).ToString("F" + dec.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
							: v.ToString("0.######", CultureInfo.InvariantCulture);
					}
					foreach (KeyValuePair<string, TextBox> kv in textBoxes)
					{
						string v = "";
						state.Texts.TryGetValue(kv.Key, out v);
						if (!string.Equals(kv.Value.Text, v ?? "", StringComparison.Ordinal))
						{
							kv.Value.Text = v ?? "";
						}
					}
					foreach (KeyValuePair<string, ComboBox> kv in comboBoxes)
					{
						string v = "";
						state.Texts.TryGetValue(kv.Key, out v);
						if (!string.IsNullOrEmpty(v) && !string.Equals(kv.Value.Text, v, StringComparison.Ordinal))
						{
							kv.Value.SelectedItem = v;
						}
					}
					foreach (KeyValuePair<string, CheckBox> kv in checkBoxes)
					{
						bool chk = false;
						state.Checks.TryGetValue(kv.Key, out chk);
						if (kv.Value.Checked != chk) kv.Value.Checked = chk;
					}
					foreach (KeyValuePair<string, DataGridView> kv in gridViews)
					{
						ControlSpec gs = FindControl(spec, kv.Key);
						DataGridView dgv = kv.Value;
						if (gs == null) continue;
						List<GridRow> visible = GetVisibleGridRows(gs, state);
						string selRowId = "";
						state.SelectedRowIds.TryGetValue(gs.Id, out selRowId);
						dgv.Rows.Clear();
						for (int r = 0; r < visible.Count; r++)
						{
							object[] vals = new object[gs.Columns.Count];
							for (int c = 0; c < gs.Columns.Count; c++)
							{
								vals[c] = FormatColumnDisplay(gs.Columns[c], visible[r]);
							}
							int idx = dgv.Rows.Add(vals);
							dgv.Rows[idx].Tag = visible[r].RowId;
							if (!string.IsNullOrEmpty(selRowId) && string.Equals(visible[r].RowId, selRowId, StringComparison.Ordinal))
							{
								dgv.Rows[idx].Selected = true;
							}
						}
					}
					foreach (KeyValuePair<string, Panel> kv in chartPanels)
					{
						kv.Value.Invalidate();
					}
					foreach (KeyValuePair<string, Label> kv in errorLabels)
					{
						string err;
						if (state.FieldErrors.TryGetValue(kv.Key, out err) && !string.IsNullOrEmpty(err))
						{
							kv.Value.Text = err;
							kv.Value.Visible = true;
						}
						else
						{
							kv.Value.Text = "";
							kv.Value.Visible = false;
						}
					}
					statusLabel.Text = string.IsNullOrEmpty(state.LastStatus) ? "就绪" : state.LastStatus;
				}
				finally
				{
					syncingUi = false;
				}
			};

			Label header = new Label
			{
				Text = string.IsNullOrWhiteSpace(spec.Title) ? "自定义小工具" : spec.Title,
				Font = titleFont,
				ForeColor = pal.Text,
				Dock = DockStyle.Top,
				AutoSize = true,
				Padding = new Padding(0, S(2), 0, S(8))
			};

			Dictionary<string, ActionSpec> actionByButton = new Dictionary<string, ActionSpec>(StringComparer.OrdinalIgnoreCase);
			for (int i = 0; i < spec.Actions.Count; i++)
			{
				ActionSpec a = spec.Actions[i];
				if (a != null && !string.IsNullOrEmpty(a.Source) && !actionByButton.ContainsKey(a.Source))
				{
					actionByButton[a.Source] = a;
				}
			}

			Timer uiTimer = null;
			bool hasTimerAction = false;
			for (int i = 0; i < spec.Actions.Count; i++)
			{
				string op = (spec.Actions[i].Op ?? "").ToLowerInvariant();
				if (op == "timerstart" || op == "timerstop" || op == "timerreset")
				{
					hasTimerAction = true;
					break;
				}
			}
			if (hasTimerAction)
			{
				uiTimer = new Timer { Interval = 1000 };
				uiTimer.Tick += delegate
				{
					bool changed = false;
					List<string> keys = new List<string>(state.TimerRunning.Keys);
					for (int i = 0; i < keys.Count; i++)
					{
						string k = keys[i];
						if (!state.TimerRunning[k]) continue;
						decimal cur = 0m;
						state.Numbers.TryGetValue(k, out cur);
						if (cur > 0m)
						{
							state.Numbers[k] = cur - 1m;
							changed = true;
						}
						else
						{
							state.TimerRunning[k] = false;
							state.LastStatus = "倒计时结束";
							changed = true;
						}
					}
					if (changed) refreshAll();
				};
				uiTimer.Start();
			}

			TableLayoutPanel contentPanel = new TableLayoutPanel
			{
				Dock = DockStyle.Top,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = 1,
				BackColor = pal.Bg,
				Padding = new Padding(0, S(2), 0, S(8))
			};
			contentPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

			FlowLayoutPanel buttonBar = null;
			List<Control> pendingInputCards = new List<Control>();
			List<Control> pendingKpiCards = new List<Control>();

			Action flushButtonBar = delegate
			{
				if (buttonBar != null)
				{
					contentPanel.Controls.Add(buttonBar);
					buttonBar = null;
				}
			};

			Action flushInputCards = delegate
			{
				if (pendingInputCards.Count == 0) return;
				int cols = pendingInputCards.Count == 1 ? 1 : (pendingInputCards.Count == 2 ? 2 : 3);
				TableLayoutPanel grid = new TableLayoutPanel
				{
					Dock = DockStyle.Top,
					AutoSize = true,
					AutoSizeMode = AutoSizeMode.GrowAndShrink,
					ColumnCount = cols,
					BackColor = Color.Transparent,
					Margin = new Padding(0, S(2), 0, S(4))
				};
				for (int cIdx = 0; cIdx < cols; cIdx++)
				{
					grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / cols));
				}
				for (int k = 0; k < pendingInputCards.Count; k++)
				{
					Control card = pendingInputCards[k];
					card.Dock = DockStyle.Fill;
					card.Margin = new Padding(0, S(2), (k % cols == cols - 1) ? 0 : S(10), S(4));
					grid.Controls.Add(card, k % cols, k / cols);
				}
				contentPanel.Controls.Add(grid);
				pendingInputCards.Clear();
			};

			Action flushKpiCards = delegate
			{
				if (pendingKpiCards.Count == 0) return;
				int cols = Math.Min(3, pendingKpiCards.Count);
				TableLayoutPanel kpiGrid = new TableLayoutPanel
				{
					Dock = DockStyle.Top,
					AutoSize = true,
					AutoSizeMode = AutoSizeMode.GrowAndShrink,
					ColumnCount = cols,
					BackColor = Color.Transparent,
					Margin = new Padding(0, S(4), 0, S(6))
				};
				for (int cIdx = 0; cIdx < cols; cIdx++)
				{
					kpiGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / cols));
				}
				for (int k = 0; k < pendingKpiCards.Count; k++)
				{
					Control card = pendingKpiCards[k];
					card.Dock = DockStyle.Fill;
					card.Margin = new Padding(0, 0, (k % cols == cols - 1) ? 0 : S(10), S(4));
					kpiGrid.Controls.Add(card, k % cols, k / cols);
				}
				contentPanel.Controls.Add(kpiGrid);
				pendingKpiCards.Clear();
			};

			Action flushAllGroups = delegate
			{
				flushButtonBar();
				flushInputCards();
				flushKpiCards();
			};

			for (int i = 0; i < spec.Controls.Count; i++)
			{
				ControlSpec c = spec.Controls[i];
				if (c == null) continue;
				string kind = (c.Kind ?? "").Trim().ToLowerInvariant();

				if (kind == "button")
				{
					flushInputCards();
					flushKpiCards();
					if (buttonBar == null)
					{
						buttonBar = new FlowLayoutPanel
						{
							AutoSize = true,
							AutoSizeMode = AutoSizeMode.GrowAndShrink,
							FlowDirection = FlowDirection.LeftToRight,
							WrapContents = true,
							Margin = new Padding(0, S(4), 0, S(6)),
							BackColor = Color.Transparent
						};
					}
					ActionSpec boundAct = null;
					actionByButton.TryGetValue(c.Id, out boundAct);
					bool isHostOnly = boundAct != null &&
						(string.Equals(boundAct.Op, "exporttable", StringComparison.OrdinalIgnoreCase) ||
						 string.Equals(boundAct.Op, "hostaction", StringComparison.OrdinalIgnoreCase));
					bool primaryStyle = (buttonBar.Controls.Count == 0);
					Button btn = new Button
					{
						Text = string.IsNullOrEmpty(c.Text) ? c.Id : c.Text,
						Font = boldFont,
						AutoSize = true,
						MinimumSize = new Size(S(88), S(34)),
						Padding = new Padding(S(12), S(4), S(12), S(4)),
						Margin = new Padding(0, 0, S(8), S(6)),
						FlatStyle = FlatStyle.Flat,
						BackColor = primaryStyle ? pal.Accent : pal.SecondaryBtn,
						ForeColor = primaryStyle ? pal.AccentText : pal.Text,
						Cursor = Cursors.Hand
					};
					btn.FlatAppearance.BorderColor = primaryStyle ? pal.Accent : pal.Border;
					if (isHostOnly && requestHostAction == null)
					{
						btn.Enabled = false;
						btn.Text = btn.Text + " (需宿主)";
					}
					else if (boundAct != null)
					{
						ActionSpec captured = boundAct;
						btn.Click += delegate
						{
							if (string.Equals(captured.Op, "exporttable", StringComparison.OrdinalIgnoreCase) ||
								string.Equals(captured.Op, "hostaction", StringComparison.OrdinalIgnoreCase))
							{
								if (requestHostAction != null)
								{
									string hostId = !string.IsNullOrEmpty(captured.HostActionId) ? captured.HostActionId : captured.Op;
									requestHostAction(hostId + "|" + (captured.Target ?? ""));
								}
								return;
							}
							if (string.Equals(captured.Op, "deleteselectedrow", StringComparison.OrdinalIgnoreCase))
							{
								DialogResult dr = MessageBox.Show(root.FindForm(), "确定删除当前选中的记录吗？", "确认删除", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
								if (dr != DialogResult.Yes) return;
							}
							string err;
							if (!TryApplyAction(spec, state, captured.Id, out err))
							{
								state.LastStatus = err;
							}
							refreshAll();
						};
					}
					buttonBar.Controls.Add(btn);
					continue;
				}

				if (kind == "numberlabel")
				{
					flushButtonBar();
					flushInputCards();
					TableLayoutPanel card = new TableLayoutPanel
					{
						BackColor = pal.Card,
						Padding = new Padding(S(14), S(10), S(14), S(10)),
						AutoSize = true,
						AutoSizeMode = AutoSizeMode.GrowAndShrink,
						ColumnCount = 1,
						RowCount = 2
					};
					card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
					card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
					card.RowStyles.Add(new RowStyle(SizeType.AutoSize));

					Label cap = new Label
					{
						Text = c.Text ?? c.Id,
						Font = smallFont,
						ForeColor = pal.SubText,
						AutoSize = true,
						Margin = new Padding(0, 0, 0, S(4))
					};
					Label valLbl = new Label
					{
						Text = "0",
						Font = numFont,
						ForeColor = pal.Accent,
						AutoSize = true,
						Margin = new Padding(0, 0, 0, S(2))
					};
					card.Controls.Add(cap, 0, 0);
					card.Controls.Add(valLbl, 0, 1);
					numberLabels[c.Id] = valLbl;
					pendingKpiCards.Add(card);
					continue;
				}

				if (kind == "text" || kind == "number" || kind == "choice" || kind == "check")
				{
					flushButtonBar();
					flushKpiCards();
					TableLayoutPanel fieldBox = new TableLayoutPanel
					{
						AutoSize = true,
						AutoSizeMode = AutoSizeMode.GrowAndShrink,
						ColumnCount = 1,
						BackColor = Color.Transparent,
						Padding = new Padding(0)
					};
					fieldBox.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

					if (kind == "check")
					{
						CheckBox chk = new CheckBox
						{
							Text = c.Text ?? c.Id,
							Font = bodyFont,
							ForeColor = pal.Text,
							AutoSize = true,
							Margin = new Padding(0, S(14), 0, S(4))
						};
						string capturedId = c.Id;
						chk.CheckedChanged += delegate
						{
							if (syncingUi) return;
							state.Checks[capturedId] = chk.Checked;
						};
						checkBoxes[c.Id] = chk;
						fieldBox.Controls.Add(chk, 0, 0);
					}
					else
					{
						Label lbl = new Label
						{
							Text = string.IsNullOrEmpty(c.Text) ? c.Id : c.Text,
							Font = smallFont,
							ForeColor = pal.SubText,
							AutoSize = true,
							Margin = new Padding(0, 0, 0, S(3))
						};
						fieldBox.Controls.Add(lbl, 0, 0);
						if (kind == "choice")
						{
							ComboBox cb = new ComboBox
							{
								DropDownStyle = ComboBoxStyle.DropDownList,
								Font = bodyFont,
								BackColor = pal.InputBg,
								ForeColor = pal.Text,
								Dock = DockStyle.Fill,
								Margin = new Padding(0)
							};
							for (int k = 0; k < c.Options.Count; k++) cb.Items.Add(c.Options[k]);
							if (cb.Items.Count > 0) cb.SelectedIndex = 0;
							string capturedId = c.Id;
							cb.SelectedIndexChanged += delegate
							{
								if (syncingUi) return;
								state.Texts[capturedId] = cb.SelectedItem != null ? cb.SelectedItem.ToString() : "";
							};
							comboBoxes[c.Id] = cb;
							fieldBox.Controls.Add(cb, 0, 1);
						}
						else
						{
							TextBox tb = new TextBox
							{
								Font = bodyFont,
								BackColor = pal.InputBg,
								ForeColor = pal.Text,
								BorderStyle = BorderStyle.FixedSingle,
								Dock = DockStyle.Fill,
								Margin = new Padding(0)
							};
							Label errLbl = new Label
							{
								Font = smallFont,
								ForeColor = pal.Danger,
								AutoSize = true,
								Visible = false,
								Margin = new Padding(0, S(2), 0, 0)
							};
							string capturedId = c.Id;
							tb.TextChanged += delegate
							{
								if (syncingUi) return;
								state.Texts[capturedId] = tb.Text ?? "";
							};
							textBoxes[c.Id] = tb;
							errorLabels[c.Id] = errLbl;
							fieldBox.Controls.Add(tb, 0, 1);
							fieldBox.Controls.Add(errLbl, 0, 2);
						}
					}
					pendingInputCards.Add(fieldBox);
					continue;
				}

				flushAllGroups();

				if (kind == "label")
				{
					Label lbl = new Label
					{
						Text = c.Text ?? "",
						Font = bodyFont,
						ForeColor = pal.Text,
						AutoSize = true,
						Margin = new Padding(0, S(4), 0, S(4))
					};
					contentPanel.Controls.Add(lbl);
				}
				else if (kind == "grid")
				{
					Label lbl = new Label
					{
						Text = string.IsNullOrEmpty(c.Text) ? "数据表" : c.Text,
						Font = boldFont,
						ForeColor = pal.Text,
						AutoSize = true,
						Margin = new Padding(0, S(6), 0, S(4))
					};
					contentPanel.Controls.Add(lbl);

					DataGridView dgv = new DataGridView
					{
						Dock = DockStyle.Top,
						Height = S(210),
						AllowUserToAddRows = false,
						AllowUserToDeleteRows = false,
						SelectionMode = DataGridViewSelectionMode.FullRowSelect,
						MultiSelect = false,
						RowHeadersVisible = false,
						AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
						ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
						BackgroundColor = pal.Card,
						BorderStyle = BorderStyle.FixedSingle,
						EnableHeadersVisualStyles = false,
						Font = bodyFont,
						GridColor = pal.Border
					};
					dgv.RowTemplate.Height = S(28);
					dgv.ColumnHeadersDefaultCellStyle.BackColor = pal.SecondaryBtn;
					dgv.ColumnHeadersDefaultCellStyle.ForeColor = pal.Text;
					dgv.ColumnHeadersDefaultCellStyle.Font = boldFont;
					dgv.ColumnHeadersDefaultCellStyle.Padding = new Padding(S(4), S(4), S(4), S(4));
					dgv.DefaultCellStyle.BackColor = pal.Card;
					dgv.DefaultCellStyle.ForeColor = pal.Text;
					dgv.AlternatingRowsDefaultCellStyle.BackColor = pal.GridAlt;
					dgv.DefaultCellStyle.SelectionBackColor = pal.Accent;
					dgv.DefaultCellStyle.SelectionForeColor = pal.AccentText;

					for (int colIdx = 0; colIdx < c.Columns.Count; colIdx++)
					{
						ColumnSpec col = c.Columns[colIdx];
						DataGridViewTextBoxColumn gc = new DataGridViewTextBoxColumn
						{
							Name = col.Id,
							HeaderText = col.Text,
							ReadOnly = string.Equals(col.Kind, "average", StringComparison.OrdinalIgnoreCase),
							SortMode = DataGridViewColumnSortMode.NotSortable
						};
						dgv.Columns.Add(gc);
					}

					ControlSpec capturedGrid = c;
					dgv.SelectionChanged += delegate
					{
						if (syncingUi) return;
						if (dgv.SelectedRows.Count > 0 && dgv.SelectedRows[0].Tag is string)
						{
							state.SelectedRowIds[capturedGrid.Id] = (string)dgv.SelectedRows[0].Tag;
						}
					};
					dgv.CellEndEdit += delegate(object sender, DataGridViewCellEventArgs e)
					{
						if (syncingUi || e.RowIndex < 0 || e.ColumnIndex < 0 || e.ColumnIndex >= capturedGrid.Columns.Count) return;
						string rowId = dgv.Rows[e.RowIndex].Tag as string;
						if (string.IsNullOrEmpty(rowId)) return;
						ColumnSpec col = capturedGrid.Columns[e.ColumnIndex];
						if (string.Equals(col.Kind, "average", StringComparison.OrdinalIgnoreCase)) return;
						string val = Convert.ToString(dgv.Rows[e.RowIndex].Cells[e.ColumnIndex].Value ?? "").Trim();
						if (val == "待补") val = "";
						if (string.Equals(col.Kind, "number", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(val))
						{
							decimal num;
							if (!decimal.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out num) ||
								(col.HasMin && num < col.MinValue) || (col.HasMax && num > col.MaxValue))
							{
								state.LastStatus = string.Format("“{0}”数值无效或超出范围", col.Text);
								refreshAll();
								return;
							}
							val = num.ToString(CultureInfo.InvariantCulture);
						}
						List<GridRow> rows;
						if (state.Grids.TryGetValue(capturedGrid.Id, out rows))
						{
							for (int r = 0; r < rows.Count; r++)
							{
								if (string.Equals(rows[r].RowId, rowId, StringComparison.Ordinal))
								{
									rows[r].Cells[col.Id] = val;
									break;
								}
							}
						}
						refreshAll();
					};
					gridViews[c.Id] = dgv;
					contentPanel.Controls.Add(dgv);
				}
				else if (kind == "bar")
				{
					Panel chart = new Panel
					{
						Dock = DockStyle.Top,
						Height = S(150),
						BackColor = pal.Card,
						Margin = new Padding(0, S(6), 0, S(6))
					};
					ControlSpec capturedBar = c;
					chart.Paint += delegate(object sender, PaintEventArgs e)
					{
						Graphics g = e.Graphics;
						g.Clear(pal.Card);
						ControlSpec srcGrid = FindControl(spec, capturedBar.DataSourceId);
						if (srcGrid == null) return;
						List<GridRow> rows = GetVisibleGridRows(srcGrid, state);
						if (rows.Count == 0)
						{
							using (Brush b = new SolidBrush(pal.SubText))
							{
								g.DrawString("暂无图表数据", smallFont, b, S(12), S(12));
							}
							return;
						}
						ColumnSpec valCol = null;
						ColumnSpec lblCol = null;
						for (int k = 0; k < srcGrid.Columns.Count; k++)
						{
							if (string.Equals(srcGrid.Columns[k].Id, capturedBar.ValueColumn, StringComparison.OrdinalIgnoreCase)) valCol = srcGrid.Columns[k];
							if (string.Equals(srcGrid.Columns[k].Id, capturedBar.LabelColumn, StringComparison.OrdinalIgnoreCase)) lblCol = srcGrid.Columns[k];
						}
						if (valCol == null) return;
						decimal maxVal = 1m;
						List<KeyValuePair<string, decimal>> pts = new List<KeyValuePair<string, decimal>>();
						for (int r = 0; r < rows.Count && pts.Count < 16; r++)
						{
							decimal v;
							if (TryComputeColumnValue(valCol, rows[r], out v))
							{
								string lbl = (lblCol != null) ? FormatColumnDisplay(lblCol, rows[r]) : ("#" + (r + 1));
								pts.Add(new KeyValuePair<string, decimal>(lbl, v));
								if (v > maxVal) maxVal = v;
							}
						}
						if (pts.Count == 0) return;
						int padL = S(16), padR = S(16), padT = S(24), padB = S(28);
						int w = Math.Max(40, chart.ClientSize.Width - padL - padR);
						int h = Math.Max(40, chart.ClientSize.Height - padT - padB);
						int barSlot = Math.Max(S(24), w / pts.Count);
						int barW = Math.Max(S(14), Math.Min(S(46), barSlot - S(12)));
						using (Brush barBrush = new SolidBrush(pal.Accent))
						using (Brush txtBrush = new SolidBrush(pal.Text))
						{
							for (int p = 0; p < pts.Count; p++)
							{
								float ratio = (float)(pts[p].Value / maxVal);
								int bh = Math.Max(2, (int)(h * ratio));
								int x = padL + p * barSlot + (barSlot - barW) / 2;
								int y = padT + (h - bh);
								g.FillRectangle(barBrush, x, y, barW, bh);
								g.DrawString(pts[p].Value.ToString("0.#", CultureInfo.InvariantCulture), smallFont, txtBrush, x, Math.Max(2, y - S(18)));
								g.DrawString(pts[p].Key, smallFont, txtBrush, x, padT + h + S(4));
							}
						}
					};
					chart.Resize += delegate { chart.Invalidate(); };
					chartPanels[c.Id] = chart;
					contentPanel.Controls.Add(chart);
				}
			}
			flushAllGroups();

			root.Controls.Add(contentPanel);
			root.Controls.Add(header);
			root.Controls.Add(statusLabel);

			root.Disposed += delegate
			{
				if (uiTimer != null)
				{
					try { uiTimer.Stop(); uiTimer.Dispose(); } catch { }
				}
				try { titleFont.Dispose(); } catch { }
				try { bodyFont.Dispose(); } catch { }
				try { boldFont.Dispose(); } catch { }
				try { numFont.Dispose(); } catch { }
				try { smallFont.Dispose(); } catch { }
			};

			refreshAll();
			return root;
		}
	}
}
