# AiDesk 离线助手

**2026-12-24 23:40 本地升级暂停**　当前可用版本仍为 v3.4.0。v4.0 已有部分源码和专项验证，选型方法与主窗接入尚未完成，未联编、未做原生审查、未交付完整包。详见 [AiDesk-v4.0-整体方案与逐步交接手册.md](./AiDesk-v4.0-整体方案与逐步交接手册.md)。

## 当前交付

- 直接使用：`release\AiDesk-MinerU-Compact\START.cmd`。
- U 盘部署：阅读 `release\USB-DEPLOYMENT.txt`，复制其中列出的 7 个文件，双击 `一键部署离线助手.cmd`。
- 源码与测试：`recovered\AiDesk`，构建入口为 `build.cmd`。
- 详细交接、实测数据、限制与下一步：`HANDOFF.md`。
- 验证记录：`verification`。

当前版本保持 Qwen3-4B-Instruct-2507 Q4_K_M，使用 Vulkan 自动选择 NVIDIA、AMD，失败回退 CPU；MinerU 图片/PDF/Word 识别与 LibreOffice 转换组件保留。

## 进度与已知限制

2026-12-05：GPU 优化、U 盘分卷部署和本轮清理已完成；本机 NVIDIA、AMD、CPU 均有验证。源码是反编译恢复版，当前目录不是 Git 仓库，因此原生 OCR 未执行。其他电脑、其他 AMD 型号、物理 FAT32 U 盘及 PDF/Word 最终回归尚未验证。详见 `HANDOFF.md`。
