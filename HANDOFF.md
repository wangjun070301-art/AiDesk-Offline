# AiDesk 离线助手交接报告

更新时间：2026-12-05。本文面向下一位接手 Agent，记录实际文件状态、已完成验证和未完成事项。

## 一、用户目标与已确定边界

1. 在不更换、不降低模型量化的前提下，优化离线助手答案生成速度。
2. 自动检测 NVIDIA、AMD 显卡；可用时加速，不可用时回退 CPU。
3. 提供 U 盘一键部署入口，部署到脚本所在目录；目标电脑不需要安装 Python、Office、CUDA 或再次下载模型。
4. FAT32 单文件必须小于 4 GiB，大归档使用分卷和 SHA-256 校验。
5. 用户已授权反编译恢复现有 AiDesk.exe、启动测速及联网下载运行库。
6. 用户最后要求清理测试文件，只保留最新版可用文件；清理已经完成，不要重复旧测试或恢复旧备份。

## 二、当前最重要的文件

项目根目录：`D:\Codex\本地部署模型`

| 内容 | 路径 | 状态 |
|---|---|---|
| 项目说明 | `README.md` | 已建立，先读 |
| 恢复源码 | `recovered\AiDesk` | 可编译，来自 ILSpy 反编译恢复 |
| 源码构建入口 | `recovered\AiDesk\build.cmd` | 已运行通过 |
| 模型服务逻辑 | `recovered\AiDesk\AiDesk\LlamaService.cs` | 已加 NVIDIA/AMD/CPU 选择及失败回退 |
| 启动加载逻辑 | `recovered\AiDesk\AiDesk\MainForm.cs` | 窗口 Shown 后加载模型 |
| 逻辑测试 | `recovered\AiDesk\tests\FocusedTests.cs` | 已通过 NVIDIA/AMD/CPU 选择测试 |
| 当前可用程序 | `release\AiDesk-MinerU-Compact` | 直接运行 `START.cmd` |
| U 盘入口 | `release\一键部署离线助手.cmd` | 调用同目录 PowerShell 脚本 |
| U 盘实现 | `release\Deploy-AiDesk.ps1` | 已独立部署验证 |
| U 盘说明 | `release\USB-DEPLOYMENT.txt` | 用户操作入口 |
| 分卷与补丁清单 | `release\deployment-manifest.json` | 包含固定 SHA-256 |
| 验证证据 | `verification` | 保留基准、部署、识别结果 |

## 三、优化实现

- 原模型保持 `models\qwen3-4b-instruct-2507-q4_k_m.gguf`，Q4_K_M，2,497,281,120 字节。
- 原包仅带 CPU llama.cpp；新版采用统一 Vulkan 后端，同时支持 NVIDIA 和 AMD。
- `LlamaService` 使用 `llama-server.exe --list-devices` 发现 Vulkan 设备，优先 NVIDIA、其次 AMD，最后 CPU。
- GPU 进程启动或健康检查失败时，逐个回退到下一设备，最后 CPU。
- 指定测试候选设备时，设备变化必须重启服务；修复过“AMD 切到 CPU 仍错误复用 AMD”的状态问题。
- 程序窗口显示后加载模型，之后保持模型服务常驻，避免每次问答重复加载。
- 界面状态显示实际后端，例如 `就绪 · NVIDIA GPU`。
- 文档识别仍为 MinerU 2.7.6 pipeline CPU；Word 仍由内置 LibreOffice 转 PDF。本轮未把文档识别改成 GPU。
- 推理服务仅绑定 127.0.0.1，从 18082 开始选择空闲端口。

## 四、本机实测结果

机器：Windows 11 x64，AMD Ryzen 7 8745H，32 GB 内存，NVIDIA RTX 4060 Laptop 8 GB，AMD Radeon 780M。

| 后端 | 冷启动 | 第二轮首字等待 | 生成速度 |
|---|---:|---:|---:|
| 原 CPU | 2456 ms | 67 ms | 15.53 tokens/s |
| NVIDIA Vulkan | 4691 ms | 20 ms | 86.07 tokens/s |
| AMD Vulkan | 3797 ms | 56 ms | 23.81 tokens/s |

短问题实测：NVIDIA 约为原 CPU 的 5.5 倍，AMD 约为 1.5 倍。GPU 首次加载更慢，不承诺其他机器有相同比例。

通过项：源码编译、NVIDIA 启动、AMD 启动、CPU 启动、无效 GPU 回退、独立目录部署、重复部署、损坏分卷拒绝、清晰图片 OCR、真实桌面界面流式回答与完成状态。

证据：`verification\cpu-baseline.json`、`nvidia-vulkan.json`、`amd-vulkan.json`、`deployment.json`、`checks.json`、`recognition-result.txt`。

注意：桌面 UI 测试要求“只回复四个字：界面正常”时，模型产生了较长的无关代码回答。这是短指令遵循失败，不得宣称答案质量已经优化。同模型直接 API 简单问题测试能正常回答“离线部署成功”。本次未替换模型。

## 五、U 盘交付方式

复制 `release` 根目录下且只有以下 7 个文件到 U 盘根目录：

1. `一键部署离线助手.cmd`
2. `Deploy-AiDesk.ps1`
3. `deployment-manifest.json`
4. `AiDesk-Base.7z.001`，4,089,446,400 字节
5. `AiDesk-Base.7z.002`，1,400,029,593 字节
6. `aidesk-update.zip`，32,261,267 字节
7. `7za.exe`，1,335,808 字节

不要把 `release\AiDesk-MinerU-Compact` 子目录一起复制到部署根目录。双击 U 盘入口后，它会还原完整程序目录、覆盖优化补丁并校验模型和运行库。

- 所有 U 盘文件均小于 4 GiB；最后一次复核两个分卷、补丁及工具哈希均通过。
- 基础归档分两层：分卷先还原原始大 7z 到临时目录，再解出程序；ZIP 补丁由 7za.exe 解压。7zr.exe 不支持 ZIP，已淘汰并删除。
- 大型临时归档不能落在 FAT32 U 盘；部署需要约 13 GB 临时与目标空间，建议 U 盘至少 16 GB，系统临时盘另需约 6 GB。
- 模型、程序、补丁、7za.exe 全部随 U 盘携带，因此可离线部署；旧说明中的“首次需要联网”不准确。
- `Deploy-AiDesk.ps1` 仍包含用于 `Get-File` 的 URL/断点续传逻辑，但正常 U 盘部署使用本地文件。
- 部署时会清理本包的残留模型进程；若 AiDesk 主窗口仍运行，会拒绝覆盖，提示先关闭。

## 六、源码、构建与重建限制

- 原先找不到原始源码；源码由用户授权后从 AiDesk.exe 恢复，不是原作者源仓库。
- 目标为 .NET Framework 4.0，C# 5，通过系统 `Framework64\v4.0.30319\csc.exe` 编译；`AiDesk.csproj` 已标记 LangVersion 5。
- 当前机器 PATH 没有 `dotnet`。ILSpy 运行时和 SDK 等本轮工具均已清理，不应假定它们仍存在。
- `build.cmd` 已验证可编译和运行 FocusedTests。修改后需把生成的 `build\AiDesk.exe` 更新到发布目录，并做对应回归。
- `aidesk-update.zip` 含当前 AiDesk.exe、配置、说明及 24 个 llama 运行库文件；修改任一补丁内容后，必须重建补丁与 `deployment-manifest.json`，否则哈希校验会拒绝。
- 原先用于重建补丁/分卷的 `Build-Deployment.ps1` 已随测试缓存删除。不要假称还能一键重建所有交付物；需要重建时先写最小构建脚本并测试。
- 旧备份 `backups\AiDesk-MinerU-Compact-original.7z` 已按用户清理要求删除。`backups` 只剩说明文本，其“旧版回退”描述已过时，不要再把旧归档当作现有回退。

## 七、清理后的实际状态

- 2026-12-05 前清理了 `D:\Codex\_work\aidesk-optimize-20261129`，约 45.34 GiB。
- 删除了旧备份约 5.11 GiB、编译输出、运行日志和 PID 残留；总释放约 50.45 GiB。
- 未删除其他任务或用户文件；剪贴板截图不属于本轮，未删除。
- 检查当时无 AiDesk.exe 或 llama-server.exe 残留进程。
- 当前没有实际 Git 仓库。`git -C D:\Codex\本地部署模型 rev-parse --show-toplevel` 返回 not a git repository。

## 八、未完成事项与新 Agent 下一步

1. **原生 OCR 未完成**：已运行 `ocr review --preview --repo D:\Codex\本地部署模型`，CLI 返回“is not a git repository”。不得声称全面 OCR 审查通过，也不得仅为审查初始化仓库或提交。
2. **独立安全审查未完成**：原审查代理超时且被中断，无可用结论。若后续涉及对外接口、密钥或部署路径安全改动，需要重新按规则审计。
3. **没有物理 FAT32 U 盘或其他电脑实测**：只做了同机独立目录部署、单文件大小、哈希、OCR 和 UI 验证。其他 AMD 型号未实测，不能把本机结果称为跨平台全量通过。
4. **PDF/Word 本轮未分别做最终回归**：清晰图片 MinerU 已实测通过，PDF 和 Word 链路未产生本轮最终证据。
5. **源码为恢复版**：后续改动先做最小必要修改，避免重写未涉及的反编译代码；测试应优先复现问题。

如果新任务只是使用助手：运行 `release\AiDesk-MinerU-Compact\START.cmd`，无需重新构建。

如果新任务是修改源码或部署脚本：先读 `README.md`、本文件和 `.learnings`，再按项目盘问、测试、OCR、清理规则执行；不要重新运行旧测速脚本或假定它们仍存在。

