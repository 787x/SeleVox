# PR #40 · CUDA 显卡自动管理验证

## 自动化

- Release 构建零警告、零错误。`scripts/Test-CI.ps1` 通过 570 项，跳过 1 项需真实 VB-CABLE 的测试。`scripts/Test-OcrWorkerIntegration.ps1` 通过 36 项。覆盖三种已保存策略、旧版默认值、拒绝与记住、确认期间取消及状态变化、ASUS 两组端点和异常应答、等待超时及并发去重。Worker fixture 另外覆盖探测崩溃和挂起、设备未就绪后用新进程恢复、模型复用、候选模型隔离和既有取消路径。
- 本地用固定 llama.cpp/CUDA 构建目录重新编译新版原生模块，执行 ABI 自检。用开发部署脚本准备成套的 Worker 协议 2 和 ABI 2，握手通过。实机 Eco 时探测有配套的 Q4_K_M 模型，返回 14（未发现 CUDA 设备）。
- 用本地打包后的 Worker 测试真实模型文件。截断的语言 GGUF 返回 3，误选的投影器返回 5，均先于 CUDA 就绪判断。
- 软件凭固件和已安装 PCI 硬件证据判断兼容性。测试无需 G-Helper 运行依赖，模拟测试不会改变真实显卡模式。

## 发布验证

以实现提交 `a763558` 的原生二进制、固定依赖和新版清单运行 `Publish-Windows.ps1`、`Test-Packaging.ps1`。本地测试版本的 Setup、Portable、CLI、SHA-256 及解压文件一致性通过。运行时校验拒绝缺文件、错误架构、哈希变化和旧协议版本。真实标准用户安装升级、修复及卸载由 GitHub CI 的隔离环境覆盖，本地未执行该步骤。

## ASUS 实机

2026 年 12 月 2 日在用户授权的 ASUS ROG Strix G16 G614FP 上执行。BIOS G614FP.317，Windows 11 家庭版 build 26300，AMD Radeon 核显，GeForce RTX 5070 Laptop GPU，NVIDIA 驱动 616.92。测试用普通非提权会话，ATKACPI 读取和退出 Eco 均成功。测试时系统已有 G-Helper 进程。SeleVox 只使用自身的 ACPI 模块和 CUDA Worker。测试用 STA 宿主拉起真实确认框，调用生产 XiaomiOcr 与 ScreenOcr，使用固定测试图和真实 GGUF 推理。

| 场景 | 实际观察 |
|---|---|
| Eco 关闭确认框、点击取消，以及保存「不切换」 | 均保留 Eco。 |
| Eco 确认切换并勾选记住 | 实际切换到 Standard，同一次模型测试成功。两轮从切换进度到探测完成分别约 8.4 秒、5.6 秒。实机宿主记住回调和设置持久化分别由实机及离线用例验证。 |
| Standard 连续识别 | 相同 Worker PID 和模型重复识别。 |
| 外部关闭独显后继续使用同一宿主 | 外部 Eco 指令确认生效。已加载模型的 Worker 超时并退出，宿主存活。下一次请求在自动策略下恢复至 Standard，约 5.0 秒后 CUDA 就绪并识别切换前准备的图像。实机宿主为该故障用例设置了 15 秒 Worker 请求超时，产品保留原有推理超时。 |
| 再次由外部切回 Eco | 测试端收到固件返回 0。之后固件仍报告 Standard，但 Windows 未枚举 NVIDIA 设备。停止重复发送指令。无残留 OCR Worker。 |

实机已覆盖模型确认、拒绝、关闭、不切换、自动恢复和连续复用。屏幕热键与真实鼠标框选后续跑、OCR 自动复制/朗读/问 AI 的实机联动、Ultimate、G-Helper 主动策略竞争及三轮完整切换仍需验收。自动化用例另覆盖截图路由、Tesseract、取消及后续动作。

## 复现剩余实机场景

在支持即时切换且已知可以恢复的 ASUS Windows 11 测试机上准备配套模型。首先在 Standard 中测试并保存模型，打开固定的中英混排图片，记录 SeleVox 及 Worker PID。

1. 在厂商显卡管理界面切到 Eco，按 `Ctrl+Alt+O` 框选固定图片并确认切换。检查只出现一次询问，结果来自原截图。用相同截图路径复测自动和不切换策略。
2. 启用 OCR 完成后复制、朗读或问 AI，分别检查实际动作。另一次在确认或恢复等待期间取消，检查没有结果和后续动作。
3. 保持同一 SeleVox 实例至少完成三轮 Eco/Standard 测试，包括模型加载或推理期间外部关闭独显。检查故障隔离、后续恢复、退出清理与 Worker PID。若外部控制令固件状态与 CUDA 不一致，记录固件状态、设备枚举和驱动恢复过程。
4. 在预先配置为 Ultimate 的测试机运行 OCR，检查模式保持。再用已启用外部电源策略的 G-Helper 或 Armoury Crate 环境观察是否出现重复写入。SeleVox 不会发出 MUX 指令。
5. 在干净的标准用户虚拟机用 Setup 与解压后的 Portable 重复。保留升级前用户配置和外部模型，检查升级后的配套运行时、修复与卸载。

历史验收见 [PR #39 CUDA Worker 验证](OcrCudaWorker.md)。


## PR #40 审查修复复测

历史表格保留原观察。此次修复在复用 Worker 前有界读取固件模式，确认 Eco 即强制回收旧进程并在新进程探测。推理中收到明确的 CUDA 设备错误且确认 Eco 时，可用原图恢复一次。设置页、初次探测、缓存检查和切换后的轮询共用一条 ACPI 访问通道。超时或取消只结束托管等待，底层调用真正返回前保持其独占性。

2026 年 12 月 2 日，在同一台 ASUS ROG Strix G16 G614FP、BIOS G614FP.317、RTX 5070 Laptop GPU、NVIDIA 616.92 上，先只读确认本机仍处于此前的 Standard half-state。用户从厂商界面恢复 Standard 后，`nvidia-smi` 重新枚举独显。用户授权的 STA 实机宿主调用生产截屏、OCR 和确认窗口代码，使用真实 Q4_K_M 和配套 mmproj。Worker 使用产品默认超时。

| 场景 | 本轮观察 |
|---|---|
| 已缓存模型，外部切至 Eco 后第一次 OCR，询问策略 | Standard 先识别真实桌面裁剪图，加载 Worker PID 2704。外部 Eco 返回 1，模式读回为 Eco，旧 Worker 仍存活。宿主 PID 25984 不变。第一次请求提示一次，确认后约 13.7 秒 CUDA 就绪，约 15.1 秒由新 Worker PID 22544 识别切换前原截图。后续 Standard 请求复用模型，退出后 Worker 全部退出，模式为 Standard。 |
| 已缓存模型，外部切至 Eco 后第一次 OCR，自动策略 | 独立的一轮实机宿主 PID 29460，从 Standard 加载 Worker PID 30376。外部 Eco 返回 1，旧 Worker 仍在。首次请求无弹窗，约 13.7 秒 CUDA 就绪、约 15.1 秒由 Worker PID 10012 识别原截图。退出时为 Standard，无残留 Worker。 |

该实机宿主从真实桌面截图中按坐标裁剪并调用生产 OCR，未通过 SeleVox 全局热键或鼠标框选。真实热键和鼠标操作、OCR 自动复制/朗读/问 AI、Ultimate、三轮完整切换及外部电源策略竞争仍需在独立实机场景验收。剩余步骤见上文。

本轮 Release 构建零警告、零错误，离线 575 项通过、1 项 VB-CABLE 跳过，Worker 集成 48 项通过。新增回归使用真实协议 Worker fixture 检查旧进程退出顺序，并在失效 Worker 收到识别请求时留下测试标记。已覆盖询问、自动、不切换、拒绝、模型测试、健康复用、模式不明和明确设备失效后的单次恢复。ACPI 替身验证初次读取、切换前复查、写入和轮询挂起时的实际调用次数、同通道竞争、超时、取消及退出。
