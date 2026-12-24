# AiDesk 离线 AI 助手 — 项目交接文档（Agent 接手指南）

**2026-12-24 23:40 本地升级暂停**　当前可用版本仍为 v3.4.0。v4.0 已有部分源码和专项验证，选型方法与主窗接入尚未完成，未联编、未做原生审查、未交付完整包。详见 [AiDesk-v4.0-整体方案与逐步交接手册.md](./AiDesk-v4.0-整体方案与逐步交接手册.md)。

> **当前版本**：`v3.4.0`（Git `main` 最新提交：`9d07311`）
> **工作区路径**：`d:\Codex\本地部署模型\`
> **定位**：100% 离线、U 盘免安装便携的 Windows 桌面 AI 助手（内置本地 `Qwen3-4B-Instruct-2507 Q4_K_M` 模型 + 高速 OCR/PDF 混合引擎 + Office 全家桶读写 + 本地知识库 RAG + 内核级纯 CPU 防卡死守护）。

---

## 1. 核心约束与红线（接手前必读）

1. **模型体积与硬件底线**：
   - 默认主模型保持 `qwen3-4b-instruct-2507-q4_k_m.gguf`（2.38 GB），必须兼容 **FAT32 U 盘（单文件 < 4 GiB）** 与 **8 GB 内存纯 CPU 笔记本**，同时兼容 NVIDIA/AMD Vulkan 独显。
2. **编译器语法限制（极其重要）**：
   - 主程序使用系统自带 **`.NET Framework 4.0` `csc.exe`（C# 5.0 语法）** 编译，零 Visual Studio / MSBuild 依赖。
   - **禁止使用 C# 6+ 语法**：不能用 `$""` 字符串插值、`?.` 空传播、`nameof()`、表达式体成员、`out var`、以及 `catch {}` 块内的 `await`（需在 `catch` 外 `await`）。
3. **版本号强制递增规范**：
   - 每次修改并重新发布软件，**必须同步递增版本号**，涉及 4 处：
     1. `recovered\AiDesk\Properties\AssemblyInfo.cs`（`AssemblyVersion`）
     2. `recovered\AiDesk\AiDesk\Updater.cs`（`CurrentVersion`）
     3. `release\latest-version.json`（`version`、`download_url`、`notes`）
     4. GitHub Release Tag（`vX.Y.Z`）
4. **脚本编码与 U 盘安全规范**：
   - 所有 `.cmd` 入口脚本必须使用 **纯 ASCII + CRLF**，且启动后立即 `cd /d "%SystemDrive%\"`（避免占住 U 盘工作目录导致无法安全弹出）。
   - 所有 `.ps1` 脚本必须使用 **UTF-8 with BOM + CRLF**。
   - 所有子进程（`llama-server.exe`、`python.exe`）必须纳入 Win32 `ProcessJob`（开启 `KILL_ON_JOB_CLOSE`），确保关闭/崩溃时 0ms 清理所有子进程。
5. **不破坏现有功能**：
   - 任何优化都必须通过全部 **27/27 自动化回归测试**（含真实 WinForms 窗体零截断、零重叠、零白屏、零 GDI 句柄泄漏门禁）。

---

## 2. 仓库与外部发布资产

| 资源 | 地址 / 路径 | 说明 |
| :--- | :--- | :--- |
| **GitHub 公开仓库** | `https://github.com/wangjun070301-art/AiDesk-Offline` | `gh` CLI 已登录 `wangjun070301-art` |
| **最新 GitHub Release** | `https://github.com/wangjun070301-art/AiDesk-Offline/releases/tag/v3.4.0` | 包含 `AiDesk.exe`、`aidesk-update.zip`、`AiDesk-Online-Deploy.cmd`、`AiDesk-Repair.cmd`、`deployment-manifest.json` |
| **魔搭国内高速 CDN** | `https://www.modelscope.cn/models/makabakawangjun/AiDesk-Offline` | 存放 5.36 GB 基础 7z 分卷、`7za.exe`、`github-release-manifest.json`、`Install-FromGitHub.ps1`（推送需使用用户提供的 ModelScope SDK Token + `modelscope.hub.api.HubApi`） |
| **0.6B 投机加速模型源** | `https://www.modelscope.cn/models/unsloth/Qwen3-0.6B-GGUF/resolve/master/Qwen3-0.6B-Q4_K_M.gguf` | 378.3 MB，纯 CPU 2x 投机解码可选下载包（下载后存为 `models\draft.gguf`） |
| **本地便携包目录** | `d:\Codex\本地部署模型\release\AiDesk-MinerU-Compact\` | 完整可运行便携包（未入 git，已被 `.gitignore` 忽略） |

---

## 3. 目录结构与核心源码职责

### 3.1 关键目录
- `recovered\AiDesk\AiDesk\`：主程序 C# 源码（28 个 `.cs` 文件）
- `recovered\AiDesk\build.cmd`：一键编译 `AiDesk.exe` + 嵌入内嵌资源 + 编译并自动运行 `FocusedTests.exe`
- `recovered\AiDesk\tests\FocusedTests.cs`：**27 项自动化单元与真窗体防回归门禁**
- `release\AiDesk-MinerU-Compact\runtime\mineru\offline_bootstrap.py`：Python 常驻 OCR + 页级混合 PDF 微服（编译时自动作为嵌入式资源 `AiDesk.offline_bootstrap.py` 打进 `AiDesk.exe`，热更新后自动覆写本地旧版）
- `release\AiDesk-MinerU-Compact\data\kb\builtin\`：6 本内嵌全语言技术知识库（Python / C# / Java / C++&Web&Linux / 框架模式 / 通用排错，编译时自动嵌入 `AiDesk.exe`）
- `release\一键联网部署AiDesk.cmd` + `release\Install-FromGitHub.ps1`：一键多线程联网部署脚本（优先魔搭国内 CDN）
- `release\一键修复AiDesk.cmd` + `release\Repair-AiDesk.ps1`：7 步一键诊断修复工具包

### 3.2 核心 C# 模块速查（`recovered\AiDesk\AiDesk\`）

| 模块文件 | 核心职责 |
| :--- | :--- |
| `MainForm.cs` | 主界面、`Alt+Q` 全局静默连截、全窗口递归拖拽多图/多文件/文件夹、`Ctrl+V` 多文件粘贴、确定性 `Panel` 对话列表、`NoAutoJumpPanel` 防跳顶、60ms 缩放防抖、流式自适应节流 |
| `ChatMessageView.cs` | 聊天气泡渲染引擎：确定性 `Panel` 垂直堆叠 + Win32 `EM_FORMATRANGE` 精准像素测高 + 全局共享静态字体池与单一右键菜单（零 GDI 句柄泄漏）+ 原地 `SetWidth` 调宽 + 零豆腐块 Emoji 净化 |
| `SystemGuard.cs` | **四档硬件自适应守护器**：Win32 `GlobalMemoryStatusEx` 探测真实内存与 CPU 核数 → 自动决策 `GpuFull / CpuHighCore / CpuBalanced / CpuUltraSafe` 四档参数，统一调度进程优先级与 CPU 硬封顶 |
| `ProcessJob.cs` | Win32 Job Object 封装：`KILL_ON_JOB_CLOSE`（防僵尸进程/U 盘安全弹出）+ `JOBOBJECT_CPU_RATE_CONTROL`（内核级 80%/85%/90% 硬封顶，物理留出算力防低配电脑卡死） |
| `LlamaService.cs` | `llama-server.exe` 生命周期锁、GPU/CPU 自动探测与缓存、纯 CPU 强制 `--device none --gpu-layers 0 --flash-attn off`、0.6B 投机解码启动与双层自动熔断回退至纯 4B |
| `ChatClient.cs` | SSE 流式推理客户端、尾部复读死循环熔断器、上下文与 `max_tokens` 安全钳位 |
| `MinerU.cs` | 常驻 Python OCR/PDF 微服管理（静态长连接 `SharedOcrHttp`）、内嵌 `offline_bootstrap.py` 热更新自同步、OpenMP/MKL/PyTorch 线程封顶与低内存空闲自动回收注入 |
| `PromptComposer.cs` | 固定 45 字系统指令前缀（保护 KV Cache）、三态代码意图路由、Office/RAG/通用意图分类 |
| `KnowledgeBase.cs` + `KnowledgeManagerDialog.cs` | 本地混合检索 RAG（BM25 + CJK Bigram + RRF）、14 组口语同义词扩展、严格相关性门控、6 本内嵌知识库自动种入与可视化管理 |
| `OfficeSuite.cs` + `PreviewForm.cs` | Word/Excel/PPT 原生读写、生成、快照撤销、OpenXML 校验、`.docx/.pptx` 内嵌图片直连 `/ocr_batch`、内置预览窗体 |
| `CodeAgent.cs` + `AgentToolbox.cs` + `RepoMap.cs` | 代码最小 Diff 修复、本地 Python/C# 沙箱验证、多语言报错堆栈切片、20+ 内置工具、动态工具裁剪与模糊 JSON 修复 |
| `ConversationStore.cs` + `HistorySearchDialog.cs` | 多会话管理、`SaveBackground` 异步原子存盘（防 U 盘卡 UI）、全历史检索、`Ctrl+F` 搜索弹窗与精美 HTML 复习笔记导出 |
| `Updater.cs` | 多镜像最高版本热更新（`ghfast.top` 优先 + 防 CDN 缓存时间戳）、8 线程 HTTP Range 并发下载 0.6B 加速包（手动处理 HTTP `308` 重定向 + 防杀软占用重试） |

---

## 4. 构建、测试与发布标准流

### 4.1 一键编译 + 27 项防回归门禁
```cmd
cd /d d:\Codex\本地部署模型\recovered\AiDesk
call build.cmd
```
- 产出：`recovered\AiDesk\build\AiDesk.exe`（约 414 KB，已内嵌 `offline_bootstrap.py` 与 6 本知识库）及 `FocusedTests.exe`。
- 必须看到 **`All FocusedTests passed.`**（27/27 PASS）才允许发布。

### 4.2 发布新版本（同步便携包 + GitHub Release）
1. 递增版本号（`AssemblyInfo.cs`、`Updater.cs`、`release\latest-version.json`）。
2. 运行 `build.cmd` 通过全部测试。
3. 同步可执行文件与热更压缩包：
   ```powershell
   Copy-Item 'd:\Codex\本地部署模型\recovered\AiDesk\build\AiDesk.exe' 'd:\Codex\本地部署模型\release\AiDesk-MinerU-Compact\AiDesk.exe' -Force
   Compress-Archive -Path 'd:\Codex\本地部署模型\release\AiDesk-MinerU-Compact\AiDesk.exe' -DestinationPath 'd:\Codex\本地部署模型\release\aidesk-update.zip' -Force
   ```
4. 提交并推送 `main` 分支。
5. 将 5 个发布资产复制到纯英文临时目录（避免中文文件名导致 `gh release create` 上传 404），使用 `--notes-file` 创建 GitHub Release：
   - `AiDesk.exe`
   - `aidesk-update.zip`
   - `AiDesk-Online-Deploy.cmd`（源文件 `release\一键联网部署AiDesk.cmd`）
   - `AiDesk-Repair.cmd`（源文件 `release\一键修复AiDesk.cmd`）
   - `deployment-manifest.json`

---

## 5. 关键历史踩坑与避坑备忘

1. **纯 CPU 必须显式传 `--device none --gpu-layers 0`**：否则 Vulkan 版 `llama-server` 会悄悄把层卸载到有 Bug 的核显驱动，导致吐字重复错乱（如 `TemperatureemperatureEventArgs`）。
2. **纯 CPU 用原生 `f16` KV Cache + `--flash-attn off` + `repeat_penalty = 1.0`**：比 `q8_0` 更快且无结巴。
3. **不要使用双层 `FlowLayoutPanel`**：会导致高 DPI 下文字底部被代码块切掉、以及从长对话点“新对话”时残余负坐标引起回复区全白。现状已全部重构为确定性 `Panel` + `EM_FORMATRANGE` + 锚点归零守卫，勿回退。
4. **不要在 `ChatMessageView` 内为每个气泡新建 `Font` 或 `ContextMenuStrip`**：会导致 GDI 句柄泄漏（已改为全局静态字体池 + 共享右键菜单，并由 `FocusedTests` 第 26 项自动把关）。
5. **`.NET 4.0 HttpWebRequest` 不自动跟随 HTTP `308 Permanent Redirect`**：`Updater.cs` 已手写重定向循环处理，改动下载逻辑时需保留。
6. **内置 Python 环境特性**：`runtime\mineru\python\python.exe` 为 `torch 2.15.0+cpu` + `cv2 5.1.0`，**无 `onnx` 导出包**，且 `torch.jit.optimize_for_inference` 在本机实测比原生 eager oneDNN 慢，保持原生 eager oneDNN 即可。

---

## 6. 当前待办 / 可选后续方向（已与用户讨论但尚未动工）

1. **高优先级（刚暴露的机房杀软误杀问题）**：
   - 在机房电脑运行 `一键联网部署AiDesk.cmd` 时，`Install-FromGitHub.ps1` 用 `powershell.exe` 通过 `WebClient.DownloadFile` 直接下载 `7za.exe` 到 `%TEMP%\AiDesk-Download-Cache\`，被机房杀软/Defender 当作木马下载器静默杀掉。
   - **待落地优化**：改用系统自带 `curl.exe` 下载（避免 PowerShell 直接落盘 `.exe`），下载缓存改放目标目录而非 `C:\...\Temp\`，且 `.exe` 先以临时数据文件名落盘校验 SHA-256 后再重命名，更新后同步到 GitHub 与魔搭仓库。
2. **用户明确感兴趣的纯性能深挖方向（`v3.5.0` 候选，用户已询问影响但尚未下达“全做”指令）**：
   - 多轮追问 KV Cache 锁死 + `--cache-reuse 256` 块级前缀复用；
   - 0.6B 投机解码参数调优 + 大内存（≥16GB）后台权重页预读；
   - 密集截图 OCR 宽度分桶（Width-Bucketed Batching）+ 内存流直传；
   - `Program.Main` 启动流水线并行化（窗体初始化与模型加载 100% 重叠）+ KV 磁盘缓存；
   - 独显大微批 `--ubatch-size 1024`。
3. **当前工作区未提交的临时产物**：
   - `recovered/AiDesk/build/*`（编译产物）、`Python应用开发_期末复习题（纯题目版）.docx`（测试样本）、`release/AiDesk-Online-Deploy.cmd` / `release/AiDesk-Repair.cmd`（未跟踪副本），提交代码时注意只 `git add` 真实变更的源文件。

## 2026-12-24 23:27 · v4.0 本地升级
### 已定决策
用户确认全面优化、直接做。保留 WinForms/C#5、离线 4B、低配 CPU、双厂 Vulkan、FAT32、快捷键及现有功能。允许评测额外模型（下载总量不超过 10 GB），质量优先，简单问题走确定性快速处理。单服务按硬件适配，减少重复工作，不常驻双模型。100 倍按同机实测分项核对。仅本地交付，原版并存，不发布、不推送。
### 本轮台账
|任务|状态与验收|
|---|---|
|保全原版|已完成。backups/v3.4.0-before-v4 中原程序哈希与正式包相同，源码、原文档与清单已备份。|
|同机基准|暂停。3.4 双 GPU 及长文已有记录，CPU 重跑中断，候选模型未下完。|
|推理与知识库|部分写入，主窗与模型选择尚未接通。验证上下文、简单/复杂请求、模型回退、附件检索。|
|识别与办公|隔离用例通过，真图与 PDF 待验。验证预热并发、Excel 行号及错误表名。|
|桌面交互|三种窗口尺寸及部分操作隔离通过，整包待验。验证 WinForms 实际操作及原有回归。|
|便携包与分卷|新脚本小样通过，旧补丁 28 项已核对，全量新包待做。干净打包、离线解压及异常路径验证。|
|验收|未开始。原生审查、源码、对比报告与回滚说明。|
### 文件与检查计划
1. eval/Benchmark.cs 的 Main(string[] args):int 调用真实应用服务。运行 eval/Run-Eval.ps1，记录 3.4 三后端和候选模型输出、首字与长文检索耗时。
2. recovered/AiDesk 下 tests/FocusedTests.cs、tests/DocumentTests.cs 增加超长附件、CPU、单元格与代码校验用例。运行隔离 build.cmd 确认旧版失败。
3. AiDesk/KnowledgeBase.cs 的 RecallAttachment(string text,string query,int maxChars):string 只检索当前材料。AiDesk/PromptComposer.cs、MainForm.cs 的 RunModelTurnAsync、UpdateContextMeter 一起限制请求。AiDesk/LlamaService.cs 的 EnsureRunningAsync 异步探测并按可用内存选择模型，加载失败回退。按第 2 步复测。
4. AiDesk/MinerU.cs 的 EnsureOcrServerRunning、offline_bootstrap.py 的 FastCascadeOcrEngine 和 idle_watchdog、AiDesk/OfficeSuite.cs 的 ReadWorksheetRows、AiDesk/CodeAgent.cs 的校验逻辑修正。跑 DocumentTests.Run():void 及真图片/PDF 样本。
5. AiDesk/MainForm.cs 的 BuildLayout、AddEmptyState 和 AiDesk/ChatMessageView.cs 保留快捷键，按新布局做真窗体回归和桌面交互。Properties/AssemblyInfo.cs、AiDesk/Updater.cs 标本地 4.0.0。
6. release/Build-Offline.ps1 -ExePath <程序> -OutputDir release/v4.0.0 生成 Portable 和 USB，执行 USB/Deploy-Offline.ps1 -Destination <隔离目标> 验证解压、启动、拒绝覆盖和缺卷。分卷单文件不得达到 4 GiB。
7. ocr review --preview 排除旧改动，再做原生审查。复跑基准与回归，对比报告放 verification/v4.0.0，更新 README/HANDOFF 与回滚说明。

## 2026-12-24 23:40 · 独立交接手册

用户要求先停开发，单独写明整体方案、已做范围和每步做法。已核对本地源码、现存基准与备份，整理 13 节手册 [AiDesk-v4.0-整体方案与逐步交接手册.md](./AiDesk-v4.0-整体方案与逐步交接手册.md)。此前计划中旧 Run-Eval.ps1 尚未接入新评测器，复测按手册第 4 节。文档阶段未恢复下载、测试、构建或发布。下一步等待用户明确恢复。
