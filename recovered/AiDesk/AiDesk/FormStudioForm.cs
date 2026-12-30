using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AiDesk
{
	/// <summary>
	/// C# 自定义图形界面生成与独立 EXE / 源码导出工作区（v4.6.0 第一期）。
	/// - 模板直达 + 封闭式本地 AI 规格生成（不干扰主聊天工具链与历史）；
	/// - 多轮增量修改保留已有输入与表格数据，支持修订号护栏、撤销、项目保存/重开；
	/// - 一键导出完整可读 C# 源码与独立 EXE（仅编译不自动运行，附 files.json 清单与说明）。
	/// </summary>
	internal sealed class FormStudioForm : Form
	{
		private readonly Func<string, string, CancellationToken, Task<string>> requestModelAsync;
		private readonly Func<long, bool> tryAcquireBuildSlot;
		private readonly Action<long> releaseBuildSlot;
		private readonly bool policyAllowsCompile;
		private readonly float dpiScale;

		private FormProject project;
		private long activeRequestId;
		private CancellationTokenSource activeCts;
		private Control currentLiveView;

		private TextBox goalBox;
		private ComboBox templatePicker;
		private Button generateBtn;
		private Button adjustBtn;
		private Button runCustomBtn;
		private Button undoBtn;
		private Button saveProjBtn;
		private Button openProjBtn;
		private Button exportBtn;
		private Label statusLabel;
		private string lastPreviewTempDir;

		private SplitContainer split;
		private TabControl leftTabs;
		private RichTextBox logBox;
		private RichTextBox sourceBox;
		private Panel previewHost;

		public FormStudioForm(
			Func<string, string, CancellationToken, Task<string>> requestModelAsync,
			Func<long, bool> tryAcquireBuildSlot,
			Action<long> releaseBuildSlot,
			bool policyAllowsCompile)
		{
			this.requestModelAsync = requestModelAsync;
			this.tryAcquireBuildSlot = tryAcquireBuildSlot;
			this.releaseBuildSlot = releaseBuildSlot;
			this.policyAllowsCompile = policyAllowsCompile;
			this.project = new FormProject();
			float sc = 1f;
			try
			{
				using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
				{
					sc = Math.Max(1f, g.DpiX / 96f);
				}
			}
			catch { }
			this.dpiScale = sc;

			Text = "AiDesk 小工具工作区（C# 图形界面生成 · 源码与独立 EXE 导出）";
			StartPosition = FormStartPosition.CenterParent;
			Font = new Font("Microsoft YaHei UI", 9f);
			BackColor = Color.FromArgb(245, 247, 250);

			Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
			Width = Math.Min(wa.Width - 40, Math.Max(S(880), Math.Min(S(1180), wa.Width - 40)));
			Height = Math.Min(wa.Height - 40, Math.Max(S(580), Math.Min(S(780), wa.Height - 40)));
			MinimumSize = new Size(Math.Min(S(700), wa.Width - 20), Math.Min(S(480), wa.Height - 20));

			BuildUi();
			Shown += delegate { ApplySplitRatio(); };
			SizeChanged += delegate { ApplySplitRatio(); };
			MountLiveView();
			RefreshSourcePreview();
			AppendLog("已就绪：可先选预置模板秒开，或输入需求点击「生成界面」；支持多轮「对话调整」并保留数据，完成后点击「导出源码与 EXE」。");
		}

		private int S(int px)
		{
			return (int)Math.Round(px * dpiScale);
		}

		private void ApplySplitRatio()
		{
			if (split == null || split.IsDisposed || split.Width < S(400)) return;
			int desired = Math.Max(S(260), Math.Min(S(400), (int)(split.Width * 0.34)));
			int maxAllowed = Math.Max(S(200), split.Width - S(320));
			if (desired > maxAllowed) desired = maxAllowed;
			try { split.SplitterDistance = desired; } catch { }
		}

		private void BuildUi()
		{
			TableLayoutPanel topBar = new TableLayoutPanel
			{
				Dock = DockStyle.Top,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = 1,
				RowCount = 2,
				Padding = new Padding(S(12), S(8), S(12), S(6)),
				BackColor = Color.White
			};
			topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

			TableLayoutPanel row1 = new TableLayoutPanel
			{
				Dock = DockStyle.Top,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = 2,
				Margin = new Padding(0, 0, 0, S(6))
			};
			row1.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
			row1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

			Label lbl = new Label
			{
				Text = "需求 / 调整：",
				AutoSize = true,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, S(5), S(6), S(4))
			};
			goalBox = new TextBox
			{
				Dock = DockStyle.Fill,
				Font = new Font("Microsoft YaHei UI", 9.5f),
				Text = "做一个成绩管理窗口，支持增删、搜索、按平均分降序和导出 CSV"
			};
			row1.Controls.Add(lbl, 0, 0);
			row1.Controls.Add(goalBox, 1, 0);

			FlowLayoutPanel row2 = new FlowLayoutPanel
			{
				Dock = DockStyle.Top,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				FlowDirection = FlowDirection.LeftToRight,
				WrapContents = true,
				Margin = new Padding(0)
			};

			templatePicker = new ComboBox
			{
				DropDownStyle = ComboBoxStyle.DropDownList,
				Width = S(136),
				Margin = new Padding(0, S(2), S(8), S(4))
			};
			templatePicker.Items.AddRange(new object[] { "快速模板...", "课堂计数器", "学生成绩管理", "四则计算器", "专注倒计时" });
			templatePicker.SelectedIndex = 0;
			templatePicker.SelectedIndexChanged += delegate
			{
				int idx = templatePicker.SelectedIndex;
				if (idx <= 0) return;
				FormSpec chosen = null;
				string name = "";
				if (idx == 1) { chosen = FormProject.CreateCounterTemplate(); name = "课堂计数器"; }
				else if (idx == 2) { chosen = FormProject.CreateGradeManagerTemplate(); name = "学生成绩管理"; }
				else if (idx == 3) { chosen = FormProject.CreateCalculatorTemplate(); name = "四则计算器"; }
				else if (idx == 4) { chosen = FormProject.CreateTimerTemplate(); name = "专注倒计时"; }
				templatePicker.SelectedIndex = 0;
				if (chosen != null)
				{
					project.CommitNewSpec(chosen, "载入模板：" + name, false);
					MountLiveView();
					RefreshSourcePreview();
					AppendLog("已载入内置模板：" + name + "（修订 #" + project.Revision + "，0 模型调用）");
				}
			};

			generateBtn = MakeButton("生成界面", Color.FromArgb(15, 118, 110), Color.White);
			adjustBtn = MakeButton("对话调整", Color.FromArgb(37, 99, 235), Color.White);
			runCustomBtn = MakeButton("▶ 试运行窗口", Color.FromArgb(16, 185, 129), Color.White);
			runCustomBtn.Visible = false;
			undoBtn = MakeButton("撤销", Color.FromArgb(232, 238, 245), Color.FromArgb(30, 41, 59));
			openProjBtn = MakeButton("打开项目", Color.FromArgb(232, 238, 245), Color.FromArgb(30, 41, 59));
			saveProjBtn = MakeButton("保存项目", Color.FromArgb(232, 238, 245), Color.FromArgb(30, 41, 59));
			exportBtn = MakeButton(policyAllowsCompile ? "导出源码与 EXE" : "仅导出源码(只读)", Color.FromArgb(217, 119, 6), Color.White);

			generateBtn.Click += async delegate { await GenerateDraftAsync(goalBox.Text); };
			adjustBtn.Click += async delegate { await AdjustDraftAsync(goalBox.Text); };
			runCustomBtn.Click += async delegate { await RunCustomWinFormsPreviewAsync(); };
			undoBtn.Click += delegate { OnUndoClicked(); };
			openProjBtn.Click += delegate { OnOpenProjectClicked(); };
			saveProjBtn.Click += delegate { OnSaveProjectClicked(); };
			exportBtn.Click += async delegate { await ExportProjectAsync(policyAllowsCompile); };

			row2.Controls.Add(templatePicker);
			row2.Controls.Add(generateBtn);
			row2.Controls.Add(adjustBtn);
			row2.Controls.Add(runCustomBtn);
			row2.Controls.Add(undoBtn);
			row2.Controls.Add(openProjBtn);
			row2.Controls.Add(saveProjBtn);
			row2.Controls.Add(exportBtn);

			topBar.Controls.Add(row1, 0, 0);
			topBar.Controls.Add(row2, 0, 1);

			statusLabel = new Label
			{
				Dock = DockStyle.Bottom,
				Height = S(28),
				BackColor = Color.FromArgb(238, 242, 247),
				ForeColor = Color.FromArgb(51, 65, 85),
				TextAlign = ContentAlignment.MiddleLeft,
				Padding = new Padding(S(10), 0, S(10), 0),
				Text = "项目 " + project.ProjectId + " · 修订 #1"
			};

			split = new SplitContainer
			{
				Dock = DockStyle.Fill,
				SplitterDistance = S(320),
				BackColor = Color.FromArgb(226, 232, 240)
			};

			leftTabs = new TabControl { Dock = DockStyle.Fill };
			TabPage logTab = new TabPage("变更记录与状态");
			logBox = new RichTextBox
			{
				Dock = DockStyle.Fill,
				ReadOnly = true,
				BorderStyle = BorderStyle.None,
				BackColor = Color.White,
				Font = new Font("Microsoft YaHei UI", 9f)
			};
			logTab.Controls.Add(logBox);

			TabPage srcTab = new TabPage("完整 C# 源码预览 (Program.cs)");
			sourceBox = new RichTextBox
			{
				Dock = DockStyle.Fill,
				ReadOnly = true,
				BorderStyle = BorderStyle.None,
				BackColor = Color.FromArgb(20, 24, 31),
				ForeColor = Color.FromArgb(226, 232, 240),
				Font = new Font("Consolas", 9.5f),
				WordWrap = false
			};
			srcTab.Controls.Add(sourceBox);

			leftTabs.TabPages.Add(logTab);
			leftTabs.TabPages.Add(srcTab);
			split.Panel1.Controls.Add(leftTabs);

			previewHost = new Panel
			{
				Dock = DockStyle.Fill,
				BackColor = Color.FromArgb(246, 248, 251)
			};
			split.Panel2.Controls.Add(previewHost);

			Controls.Add(split);
			Controls.Add(topBar);
			Controls.Add(statusLabel);

			FormClosing += delegate
			{
				CancelPendingRequest();
				DisposeCurrentView();
				CleanupTempPreviewDir();
			};
		}

		private void CleanupTempPreviewDir()
		{
			if (!string.IsNullOrEmpty(lastPreviewTempDir))
			{
				try { if (Directory.Exists(lastPreviewTempDir)) Directory.Delete(lastPreviewTempDir, true); } catch { }
				lastPreviewTempDir = null;
			}
		}

		private Button MakeButton(string text, Color bg, Color fg)
		{
			Button b = new Button
			{
				Text = text,
				AutoSize = true,
				MinimumSize = new Size(S(78), S(30)),
				Padding = new Padding(S(8), S(2), S(8), S(2)),
				Margin = new Padding(0, 0, S(6), S(4)),
				FlatStyle = FlatStyle.Flat,
				BackColor = bg,
				ForeColor = fg,
				Cursor = Cursors.Hand
			};
			b.FlatAppearance.BorderColor = bg;
			return b;
		}

		private void CancelPendingRequest()
		{
			CancellationTokenSource old = activeCts;
			activeCts = null;
			if (old != null)
			{
				try { old.Cancel(); } catch { }
				try { old.Dispose(); } catch { }
			}
		}

		private void DisposeCurrentView()
		{
			if (currentLiveView != null)
			{
				try { previewHost.Controls.Remove(currentLiveView); } catch { }
				try { currentLiveView.Dispose(); } catch { }
				currentLiveView = null;
			}
		}

		private void MountLiveView()
		{
			DisposeCurrentView();
			if (project == null) return;
			runCustomBtn.Visible = project.IsCustomCodeMode && policyAllowsCompile;
			if (project.IsCustomCodeMode)
			{
				Panel card = new Panel
				{
					Dock = DockStyle.Fill,
					BackColor = Color.FromArgb(246, 248, 251),
					Padding = new Padding(S(24))
				};
				TableLayoutPanel box = new TableLayoutPanel
				{
					Dock = DockStyle.Top,
					AutoSize = true,
					AutoSizeMode = AutoSizeMode.GrowAndShrink,
					ColumnCount = 1,
					BackColor = Color.White,
					Padding = new Padding(S(20))
				};
				box.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
				Label t = new Label
				{
					Text = "自由 C# WinForms 程序已编译通过：" + (project.CustomTitle ?? "自定义工具"),
					Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold),
					ForeColor = Color.FromArgb(15, 118, 110),
					AutoSize = true,
					Margin = new Padding(0, 0, 0, S(10))
				};
				Label desc = new Label
				{
					Text = "已通过本地 .NET Framework 4.0 (csc.exe) 0 错误编译校验！\r\n" +
						"• 点击下方或顶部「▶ 试运行窗口」可立即启动真实独立桌面窗口体验效果\r\n" +
						"• 在上方输入修改要求点击「对话调整」可继续添加功能（自动编译验证）\r\n" +
						"• 点击「导出源码与 EXE」即可导出完整可读 C# 源码与独立可执行程序",
					Font = new Font("Microsoft YaHei UI", 9.5f),
					ForeColor = Color.FromArgb(51, 65, 85),
					AutoSize = true,
					Margin = new Padding(0, 0, 0, S(16))
				};
				FlowLayoutPanel btns = new FlowLayoutPanel
				{
					AutoSize = true,
					AutoSizeMode = AutoSizeMode.GrowAndShrink,
					FlowDirection = FlowDirection.LeftToRight,
					WrapContents = true
				};
				Button bigRun = MakeButton("▶ 试运行独立窗口", Color.FromArgb(15, 118, 110), Color.White);
				bigRun.Enabled = policyAllowsCompile;
				bigRun.Click += async delegate { await RunCustomWinFormsPreviewAsync(); };
				Button bigExp = MakeButton(policyAllowsCompile ? "导出完整源码与 EXE" : "导出完整源码", Color.FromArgb(217, 119, 6), Color.White);
				bigExp.Click += async delegate { await ExportProjectAsync(policyAllowsCompile); };
				btns.Controls.Add(bigRun);
				btns.Controls.Add(bigExp);

				box.Controls.Add(t, 0, 0);
				box.Controls.Add(desc, 0, 1);
				box.Controls.Add(btns, 0, 2);
				card.Controls.Add(box);
				currentLiveView = card;
				previewHost.Controls.Add(currentLiveView);
				UpdateStatusBar();
				return;
			}
			if (project.Spec == null) return;
			Action<string> hostCb = delegate(string payload)
			{
				HandlePreviewHostAction(payload);
			};
			currentLiveView = FormRuntime.BuildView(project.Spec, project.State, hostCb);
			previewHost.Controls.Add(currentLiveView);
			UpdateStatusBar();
		}

		private void HandlePreviewHostAction(string payload)
		{
			string[] parts = (payload ?? "").Split('|');
			string act = parts.Length > 0 ? parts[0] : "";
			string targetId = parts.Length > 1 ? parts[1] : "";
			if (string.Equals(act, "exportCsv", StringComparison.OrdinalIgnoreCase) ||
				string.Equals(act, "exportTable", StringComparison.OrdinalIgnoreCase))
			{
				ControlSpec gs = FormRuntime.FindControl(project.Spec, targetId);
				if (gs == null) return;
				using (SaveFileDialog sfd = new SaveFileDialog())
				{
					sfd.Filter = "CSV 表格 (*.csv)|*.csv";
					sfd.FileName = FormProject.SanitizeSafeFileName(project.Spec.Title) + ".csv";
					if (sfd.ShowDialog(this) == DialogResult.OK)
					{
						string csv = FormRuntime.ExportGridToCsv(gs, project.State);
						File.WriteAllText(sfd.FileName, csv, new UTF8Encoding(true));
						AppendLog("已导出表格数据至：" + sfd.FileName);
					}
				}
			}
		}

		private void RefreshSourcePreview()
		{
			if (project.IsCustomCodeMode)
			{
				sourceBox.Text = project.CustomCSharpSource ?? "";
				return;
			}
			try
			{
				IDictionary<string, string> files = FormProject.EmitSources(project.Spec);
				sourceBox.Text = files.ContainsKey("Program.cs") ? files["Program.cs"] : "";
			}
			catch (Exception ex)
			{
				sourceBox.Text = "// 源码预览生成失败：" + ex.Message;
			}
		}

		private void UpdateStatusBar()
		{
			string modeTag = project.IsCustomCodeMode ? "自由 C# WinForms 模式" : "模板规格模式";
			string title = project.IsCustomCodeMode ? (project.CustomTitle ?? "") : (project.Spec != null ? project.Spec.Title : "");
			statusLabel.Text = string.Format("{0} · 项目 {1} · 修订 #{2} · 可撤销 {3} 步 · 标题：{4}",
				modeTag, project.ProjectId, project.Revision, project.UndoCount, title);
			undoBtn.Enabled = (project.UndoCount > 0);
		}

		private void AppendLog(string msg)
		{
			if (IsDisposed || logBox == null) return;
			logBox.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg + "\r\n");
			logBox.SelectionStart = logBox.TextLength;
			logBox.ScrollToCaret();
		}

		private void SetBusyUi(bool busy)
		{
			generateBtn.Enabled = !busy;
			adjustBtn.Enabled = !busy;
			exportBtn.Enabled = !busy;
			undoBtn.Enabled = !busy && project.UndoCount > 0;
		}

		private async Task GenerateDraftAsync(string goal)
		{
			string trimmed = (goal ?? "").Trim();
			if (string.IsNullOrEmpty(trimmed))
			{
				AppendLog("请先输入想要生成的工具需求。");
				return;
			}
			// 优先匹配内置高质量模板（0 模型调用秒开）
			FormSpec tpl;
			string tplName;
			if (FormProject.TryMatchBuiltinTemplate(trimmed, out tpl, out tplName))
			{
				project.CommitNewSpec(tpl, "模板生成：" + tplName, false);
				MountLiveView();
				RefreshSourcePreview();
				AppendLog("已命中「" + tplName + "」（0 模型调用，修订 #" + project.Revision + "）。可继续输入需求点击「对话调整」。");
				return;
			}
			if (requestModelAsync == null)
			{
				AppendLog("当前未连接本地模型，仅支持选择预置模板。");
				return;
			}

			CancelPendingRequest();
			long reqId = ++activeRequestId;
			string projId = project.ProjectId;
			long baseRev = project.Revision;
			activeCts = new CancellationTokenSource();
			CancellationToken token = activeCts.Token;

			SetBusyUi(true);
			AppendLog("需求超出预置模板，自动进入「自由 C# WinForms 源码模式」（AI 编写完整源码 + csc.exe 自动编译自愈）...");
			try
			{
				CustomCodeGenResult gen = await FormProject.GenerateAndCompileCustomWinFormsAsync(
					trimmed,
					null,
					requestModelAsync,
					delegate(string msg)
					{
						if (!IsDisposed) BeginInvoke(new Action(delegate { AppendLog(msg); }));
					},
					token,
					3);
				if (IsDisposed || token.IsCancellationRequested || reqId != activeRequestId ||
					!string.Equals(project.ProjectId, projId, StringComparison.Ordinal) || project.Revision != baseRev)
				{
					return;
				}
				if (!gen.Success)
				{
					AppendLog("自由源码生成失败（原视图已保留）：" + gen.Error);
					return;
				}
				project.CommitCustomCSharpSource(gen.Title, gen.SourceCode, "AI 生成自由 C# 界面：" + gen.Title);
				MountLiveView();
				RefreshSourcePreview();
				leftTabs.SelectedIndex = 1; // 展示完整可读 C# 源码
				AppendLog("自由 C# WinForms 生成成功：" + gen.Title + " · " + gen.Diagnostics + "（修订 #" + project.Revision + "）");
			}
			catch (OperationCanceledException)
			{
				AppendLog("已取消生成请求。");
			}
			catch (Exception ex)
			{
				AppendLog("生成异常（原视图已保留）：" + ex.Message);
			}
			finally
			{
				if (!IsDisposed) SetBusyUi(false);
			}
		}

		private async Task AdjustDraftAsync(string instruction)
		{
			string trimmed = (instruction ?? "").Trim();
			if (string.IsNullOrEmpty(trimmed))
			{
				AppendLog("请在输入框填写修改要求（如：加一列物理、切换深色主题、给画板加橡皮擦按钮）。");
				return;
			}
			if (requestModelAsync == null)
			{
				AppendLog("当前未连接本地模型，无法对话调整。");
				return;
			}

			CancelPendingRequest();
			long reqId = ++activeRequestId;
			string projId = project.ProjectId;
			long baseRev = project.Revision;
			activeCts = new CancellationTokenSource();
			CancellationToken token = activeCts.Token;

			SetBusyUi(true);
			if (project.IsCustomCodeMode)
			{
				AppendLog("正在按要求修改当前 C# WinForms 源码并自动编译验证...");
				try
				{
					CustomCodeGenResult gen = await FormProject.GenerateAndCompileCustomWinFormsAsync(
						trimmed,
						project.CustomCSharpSource,
						requestModelAsync,
						delegate(string msg)
						{
							if (!IsDisposed) BeginInvoke(new Action(delegate { AppendLog(msg); }));
						},
						token,
						2);
					if (IsDisposed || token.IsCancellationRequested || reqId != activeRequestId || project.Revision != baseRev) return;
					if (!gen.Success)
					{
						AppendLog("源码修改编译未通过（原源码已保留）：" + gen.Error);
						return;
					}
					project.CommitCustomCSharpSource(gen.Title, gen.SourceCode, "对话调整源码：" + trimmed);
					MountLiveView();
					RefreshSourcePreview();
					AppendLog("源码修改完成并编译通过：" + gen.Diagnostics + "（修订 #" + project.Revision + "）");
				}
				catch (OperationCanceledException) { AppendLog("已取消调整请求。"); }
				catch (Exception ex) { AppendLog("调整异常（原源码已保留）：" + ex.Message); }
				finally { if (!IsDisposed) SetBusyUi(false); }
				return;
			}

			AppendLog("正在生成增量修改补丁（保留现有数据与未提及控件）...");
			try
			{
				string sys = FormProject.BuildPatchSystemPrompt();
				string user = "当前窗体规格 JSON：\r\n" + FormProject.SerializeSpecJson(project.Spec) + "\r\n\r\n用户调整要求：" + trimmed;
				string raw = await requestModelAsync(sys, user, token);
				if (IsDisposed || token.IsCancellationRequested || reqId != activeRequestId ||
					!string.Equals(project.ProjectId, projId, StringComparison.Ordinal) || project.Revision != baseRev)
				{
					return;
				}
				FormSpec nextSpec;
				string summary, err;
				if (!FormProject.TryApplyPatch(project.Spec, raw, out nextSpec, out summary, out err))
				{
					AppendLog("增量修改被拒绝（原视图与数据未受影响）：" + err);
					return;
				}
				project.CommitNewSpec(nextSpec, summary, true);
				MountLiveView();
				RefreshSourcePreview();
				AppendLog("已应用增量修改（修订 #" + project.Revision + "，原数据已保留）：" + summary);
			}
			catch (OperationCanceledException)
			{
				AppendLog("已取消调整请求。");
			}
			catch (Exception ex)
			{
				AppendLog("调整异常（原视图已保留）：" + ex.Message);
			}
			finally
			{
				if (!IsDisposed) SetBusyUi(false);
			}
		}

		private void OnUndoClicked()
		{
			string err;
			if (!project.TryUndoDesign(out err))
			{
				AppendLog(err);
				return;
			}
			MountLiveView();
			RefreshSourcePreview();
			AppendLog("已撤销上一步设计修改（新修订 #" + project.Revision + "）。");
		}

		private void OnSaveProjectClicked()
		{
			using (SaveFileDialog sfd = new SaveFileDialog())
			{
				sfd.Filter = "AiDesk 窗体项目 (*.aiform.json)|*.aiform.json";
				sfd.FileName = FormProject.SanitizeSafeFileName(project.Spec.Title) + ".aiform.json";
				if (sfd.ShowDialog(this) != DialogResult.OK) return;
				try
				{
					FormProject.SaveProject(sfd.FileName, project);
					AppendLog("项目已安全保存至：" + sfd.FileName);
				}
				catch (Exception ex)
				{
					MessageBox.Show(this, "保存项目失败：" + ex.Message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
				}
			}
		}

		private void OnOpenProjectClicked()
		{
			using (OpenFileDialog ofd = new OpenFileDialog())
			{
				ofd.Filter = "AiDesk 窗体项目 (*.aiform.json)|*.aiform.json";
				if (ofd.ShowDialog(this) != DialogResult.OK) return;
				try
				{
					FormProject loaded = FormProject.LoadProject(ofd.FileName);
					CancelPendingRequest();
					project = loaded;
					MountLiveView();
					RefreshSourcePreview();
					AppendLog("已加载项目：" + ofd.FileName + "（修订 #" + project.Revision + "）");
				}
				catch (Exception ex)
				{
					MessageBox.Show(this, "打开项目失败（当前视图未改变）：" + ex.Message, "打开失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
				}
			}
		}

		private async Task RunCustomWinFormsPreviewAsync()
		{
			if (!project.IsCustomCodeMode || string.IsNullOrWhiteSpace(project.CustomCSharpSource) || !policyAllowsCompile)
			{
				return;
			}
			SetBusyUi(true);
			try
			{
				CleanupTempPreviewDir();
				lastPreviewTempDir = Path.Combine(Path.GetTempPath(), "AiDeskCustomRun_" + Guid.NewGuid().ToString("N").Substring(0, 8));
				string exePath = "";
				await Task.Run(delegate
				{
					ExportCustomCodePackageToDirectory(project, lastPreviewTempDir, true, CancellationToken.None, out exePath);
				});
				if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
				{
					Process.Start(new ProcessStartInfo { FileName = exePath, WorkingDirectory = Path.GetDirectoryName(exePath), UseShellExecute = true });
					AppendLog("已启动独立试运行窗口：" + Path.GetFileName(exePath));
				}
			}
			catch (Exception ex)
			{
				AppendLog("试运行失败：" + ex.Message);
				MessageBox.Show(this, ex.Message, "试运行失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
			}
			finally
			{
				if (!IsDisposed) SetBusyUi(false);
			}
		}

		/// <summary>
		/// 导出自由 C# WinForms 单文件源码与独立 EXE（仅编译，绝不自动启动）。
		/// </summary>
		internal static string ExportCustomCodePackageToDirectory(FormProject proj, string exportDir, bool includeExe, CancellationToken token, out string exePath)
		{
			exePath = "";
			if (proj == null || string.IsNullOrWhiteSpace(proj.CustomCSharpSource))
				throw new ArgumentException("自由模式源码为空");
			if (string.IsNullOrWhiteSpace(exportDir))
				throw new ArgumentException("导出目录不能为空");

			string srcDir = Path.Combine(exportDir, "src");
			string binDir = Path.Combine(exportDir, "bin");
			Directory.CreateDirectory(srcDir);

			string programPath = Path.Combine(srcDir, "Program.cs");
			File.WriteAllText(programPath, proj.CustomCSharpSource, new UTF8Encoding(false));
			List<string> manifestFiles = new List<string> { Path.Combine("src", "Program.cs") };

			string safeName = FormProject.SanitizeSafeFileName(proj.CustomTitle);
			if (includeExe)
			{
				Directory.CreateDirectory(binDir);
				string outExe = Path.Combine(binDir, safeName + ".exe");
				CodePreviewRunner.CompileRequest req = new CodePreviewRunner.CompileRequest
				{
					OutputExePath = outExe,
					SourceFiles = new List<string> { programPath },
					WinExe = true,
					TimeoutMs = 25000
				};
				CodePreviewRunner.CompileResult cres = CodePreviewRunner.CompileCSharpOnly(req, token);
				if (!cres.Success)
				{
					throw new InvalidOperationException("编译独立 EXE 失败（完整源码已保留在 src\\Program.cs）：\r\n" + cres.Diagnostics);
				}
				exePath = outExe;
				manifestFiles.Add(Path.Combine("bin", safeName + ".exe"));
			}

			string readme = Path.Combine(exportDir, "交付说明.txt");
			StringBuilder note = new StringBuilder();
			note.AppendLine("AiDesk 自由 C# WinForms 图形界面工具交付包");
			note.AppendLine("========================================");
			note.AppendLine("工具名称：" + (proj.CustomTitle ?? safeName));
			note.AppendLine("项目修订：#" + proj.Revision);
			note.AppendLine("运行环境：Windows + .NET Framework 4.0 及以上（无需安装 AiDesk 或模型服务）");
			note.AppendLine();
			note.AppendLine("手动复编命令：");
			note.AppendLine("  %WINDIR%\\Microsoft.NET\\Framework64\\v4.0.30319\\csc.exe /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /utf8output /out:" + safeName + ".exe /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Data.dll /reference:System.Xml.dll src\\Program.cs");
			File.WriteAllText(readme, note.ToString(), new UTF8Encoding(false));
			manifestFiles.Add("交付说明.txt");

			string manifestPath = Path.Combine(exportDir, "files.json");
			File.WriteAllText(manifestPath, FormProject.BuildExportManifestJson(exportDir, manifestFiles), new UTF8Encoding(false));
			return manifestPath;
		}

		/// <summary>
		/// 导出完整可读 C# 源码与独立 EXE（仅编译，绝不自动启动用户程序）。
		/// </summary>
		internal static string ExportPackageToDirectory(FormProject proj, string exportDir, bool includeExe, CancellationToken token, out string exePath)
		{
			if (proj != null && proj.IsCustomCodeMode)
			{
				return ExportCustomCodePackageToDirectory(proj, exportDir, includeExe, token, out exePath);
			}
			exePath = "";
			if (proj == null || proj.Spec == null) throw new ArgumentNullException("proj");
			if (string.IsNullOrWhiteSpace(exportDir)) throw new ArgumentException("导出目录不能为空");

			string srcDir = Path.Combine(exportDir, "src");
			string binDir = Path.Combine(exportDir, "bin");
			Directory.CreateDirectory(srcDir);

			IDictionary<string, string> sources = FormProject.EmitSources(proj.Spec);
			List<string> manifestFiles = new List<string>();
			List<string> csFilePaths = new List<string>();

			foreach (KeyValuePair<string, string> kv in sources)
			{
				string dest = Path.Combine(srcDir, kv.Key);
				File.WriteAllText(dest, kv.Value, new UTF8Encoding(false));
				manifestFiles.Add(Path.Combine("src", kv.Key));
				csFilePaths.Add(dest);
			}

			string safeName = FormProject.SanitizeSafeFileName(proj.Spec.Title);
			if (includeExe)
			{
				Directory.CreateDirectory(binDir);
				string outExe = Path.Combine(binDir, safeName + ".exe");
				CodePreviewRunner.CompileRequest req = new CodePreviewRunner.CompileRequest
				{
					OutputExePath = outExe,
					SourceFiles = csFilePaths,
					WinExe = true,
					TimeoutMs = 25000
				};
				CodePreviewRunner.CompileResult cres = CodePreviewRunner.CompileCSharpOnly(req, token);
				if (!cres.Success)
				{
					throw new InvalidOperationException("编译独立 EXE 失败（完整源码已保留在 src 目录）：\r\n" + cres.Diagnostics);
				}
				exePath = outExe;
				manifestFiles.Add(Path.Combine("bin", safeName + ".exe"));
			}

			string readme = Path.Combine(exportDir, "交付说明.txt");
			StringBuilder note = new StringBuilder();
			note.AppendLine("AiDesk 自定义 C# 图形界面工具交付包");
			note.AppendLine("========================================");
			note.AppendLine("工具名称：" + proj.Spec.Title);
			note.AppendLine("项目修订：#" + proj.Revision);
			note.AppendLine("运行环境：Windows + .NET Framework 4.0 及以上（无需安装 AiDesk 或模型服务）");
			note.AppendLine();
			note.AppendLine("目录结构：");
			note.AppendLine("  src\\Program.cs      - 独立入口与窗体规格定义（可读、可自由二次修改）");
			note.AppendLine("  src\\FormRuntime.cs  - 零依赖内置组件与运行库源码");
			if (includeExe) note.AppendLine("  bin\\" + safeName + ".exe  - 独立可执行程序（编译导出，未自动运行）");
			note.AppendLine("  files.json          - 本批交付文件的大小与 SHA-256 校验清单");
			note.AppendLine();
			note.AppendLine("手动复编命令（在任意装有 .NET Framework 4.0 的 Windows 电脑运行）：");
			note.AppendLine("  %WINDIR%\\Microsoft.NET\\Framework64\\v4.0.30319\\csc.exe /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /utf8output /out:" + safeName + ".exe /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Data.dll /reference:System.Xml.dll src\\Program.cs src\\FormRuntime.cs");
			File.WriteAllText(readme, note.ToString(), new UTF8Encoding(false));
			manifestFiles.Add("交付说明.txt");

			string manifestPath = Path.Combine(exportDir, "files.json");
			File.WriteAllText(manifestPath, FormProject.BuildExportManifestJson(exportDir, manifestFiles), new UTF8Encoding(false));
			return manifestPath;
		}

		private async Task ExportProjectAsync(bool includeExe)
		{
			string targetDir = null;
			using (FolderBrowserDialog fbd = new FolderBrowserDialog())
			{
				fbd.Description = includeExe
					? "选择空目录用于导出完整 C# 源码与独立 EXE（仅编译，不会自动运行）"
					: "选择空目录用于导出完整 C# 源码";
				if (fbd.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(fbd.SelectedPath))
				{
					return;
				}
				string exportTitle = project.IsCustomCodeMode ? project.CustomTitle : project.Spec.Title;
				targetDir = Path.Combine(fbd.SelectedPath, FormProject.SanitizeSafeFileName(exportTitle) + "_Export");
			}

			long slotId = DateTime.UtcNow.Ticks;
			bool slotAcquired = false;
			if (includeExe && tryAcquireBuildSlot != null)
			{
				slotAcquired = tryAcquireBuildSlot(slotId);
				if (!slotAcquired)
				{
					MessageBox.Show(this, "当前已有代码预览或编译任务正在运行，请稍候再试。", "任务忙碌", MessageBoxButtons.OK, MessageBoxIcon.Information);
					return;
				}
			}

			SetBusyUi(true);
			AppendLog("正在导出完整 C# 源码" + (includeExe ? "并编译独立 EXE（不自动运行）..." : "..."));
			try
			{
				string builtExe = "";
				string manifest = await Task.Run(delegate
				{
					return ExportPackageToDirectory(project, targetDir, includeExe, CancellationToken.None, out builtExe);
				});
				AppendLog("导出完成！交付目录：" + targetDir);
				if (!string.IsNullOrEmpty(builtExe)) AppendLog("独立 EXE：" + builtExe);
				AppendLog("校验清单：" + manifest);
				DialogResult openDir = MessageBox.Show(
					this,
					"导出成功！（仅编译，未自动启动程序）\r\n\r\n目录：" + targetDir +
					(string.IsNullOrEmpty(builtExe) ? "" : ("\r\nEXE：" + builtExe)) +
					"\r\n\r\n是否在资源管理器中打开导出目录？",
					"导出源码与 EXE 成功",
					MessageBoxButtons.YesNo,
					MessageBoxIcon.Information);
				if (openDir == DialogResult.Yes)
				{
					try { Process.Start("explorer.exe", "\"" + targetDir + "\""); } catch { }
				}
			}
			catch (Exception ex)
			{
				AppendLog("导出失败：" + ex.Message);
				MessageBox.Show(this, ex.Message, "导出失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
			}
			finally
			{
				if (slotAcquired && releaseBuildSlot != null) releaseBuildSlot(slotId);
				if (!IsDisposed) SetBusyUi(false);
			}
		}
	}
}
