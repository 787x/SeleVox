# CUDA OCR Worker 验证

## 自动化与故障注入

- Windows x64 Release 构建通过。离线 CI 测试通过，535 项通过，1 项真实 VB-CABLE 录音按原条件跳过。
- [Worker 集成测试](../scripts/Test-OcrWorkerIntegration.ps1) 通过 19 项。测试使用生产 Worker 可执行文件与独立的测试 ABI DLL，覆盖首次 CUDA 不可用后以同一组模型重建、已加载模型的设备失效、加载与推理期间的原生 abort、卡死超时、取消和成功响应竞争、无效 UTF-8 响应、帧截断和协议版本、非法图像头、约 6 MiB RGB24 传输、模型复用、候选失败和退出回收。测试 DLL 不随发行包分发。
- 独立进程探针挂起测试 Worker 后强制结束其托管宿主。Worker 无法读取管道或主动退出，仍在 3 秒观察窗口内被 Windows Job Object 回收。
- 原生 ABI 自检通过。真实 RTX 5070 Laptop GPU 上运行 Q4_K_M 的 ABI 并发测试，识别内容、忙状态、取消、释放和重试通过。现有 WPF 设置页测试以 BF16、Q4_K_M 和中文路径运行，固定图片测试、保存、连续混排识别通过。用 `CUDA_VISIBLE_DEVICES=-1` 让首个 Worker 看不到设备，随后在同一宿主恢复可见性，新的 Worker 实际加载 BF16 并完成测试与识别。该流程模拟可见性变化。
- 锁定依赖的 Windows x64 原生 Release 构建、导出与依赖检查、自包含发布、Setup 编译和版本校验均通过。Portable 解包后通过 554 个文件的逐一 SHA-256 校验和 Worker 握手。校验拒绝 Worker 缺失、篡改、x86 标记及协议版本不匹配。将 cuBLASLt 移到 PATH 后，Worker 正确报告运行时错误。安装、升级、修复和卸载的标准用户矩阵在一次性 Windows CI 运行，本次开发机未执行。

重复故障注入测试的命令如下。先按 [构建说明](../docs/OcrCuda.md#构建和运行) 完成原生构建，再执行以下命令。

```powershell
dotnet build SeleVox.slnx -c Release
./scripts/Test-OcrWorkerIntegration.ps1 -FixtureDirectory artifacts/ocr-cuda/worker-fixture
```

### PR #39 退出与断连回归

- Windows x64 Release 和原生 ABI 自检通过。离线测试 535 项通过，1 项 VB-CABLE 实机录音跳过。
- Worker 集成测试 32 项通过。仅在测试构建中注入原生释放失败、释放中止、释放挂起、响应头或响应正文截断、协议版本或请求编号非法。验证了取消、缺失 DLL、正常释放、旧进程退出后恢复，以及已有识别失败提示在清理异常后仍保留。
- 在固定独显状态的 RTX 5070 Laptop GPU 上重新通过 BF16 和 Q4_K_M 设置页模型测试与识别。显卡电源切换 A–E 仍待实机验收。

## RTX 5070 实测对比

驱动 616.92，固定中英混排图片，基线为已有 ABI 1 DLL 直接调用，改动后通过 Worker 管道调用。每种组合启动 3 个新进程，每次加载一次模型并识别 5 次。表格为 3 次的中位数。连续延迟取每次进程中后 4 次的中位数，再跨进程取中位数。RSS 是测试宿主与 Worker 的进程驻留内存合计。显存是整卡已用量相对每次开始的变化。

| 模型与路径 | 启动及模型加载 | 首次识别 | 连续识别 | RSS | 显存增量 |
|---|---:|---:|---:|---:|---:|
| BF16 直接 ABI | 5936 ms | 961 ms | 262 ms | 2144 MiB | 2862 MiB |
| BF16 Worker | 4507 ms | 763 ms | 269 ms | 2154 MiB | 2688 MiB |
| Q4_K_M 直接 ABI | 1480 ms | 367 ms | 176 ms | 1176 MiB | 1709 MiB |
| Q4_K_M Worker | 1543 ms | 413 ms | 166 ms | 1186 MiB | 1785 MiB |

这是单机小样本。系统文件缓存影响加载时间，整卡显存包含其他进程的波动。该轮连续识别没有观察到明显 IPC 退化。桌面截图转换和界面渲染未计入计时。

## 待验收的真实 GPU 切换

本机执行了固定独显状态下的推理和故障模拟。以下测试需要在支持即时切换独显电源状态的 Windows 11 实机上，通过整机厂商的显卡模式控制重复。使用同一 SeleVox 进程和有效的模型组合。打开任务管理器记录 SeleVox 与 `selevox_ocr_worker.exe` 的 PID，使用固定图片和已启用的 OCR 自动动作观察结果。

| 场景 | 操作和通过条件 |
|---|---|
| A | 仅集显启动 SeleVox，测试模型并确认 CUDA 设备或初始化错误。开启独显后再次测试，原 SeleVox PID 保持运行，识别固定图片成功。 |
| B | 独显模式测试、保存并完成一次框选，确认 Worker 保持活动。关闭独显，再点测试模型。主程序继续运行，显示 CUDA 或 Worker 错误，托盘和 Tesseract 可用。 |
| C | B 后重新启用独显，以同一模型测试并框选。新 Worker 推理成功，原 SeleVox PID 保持运行。 |
| D | 至少重复 A 至 C 三次，检查每个 SeleVox 实例最多一个活动 Worker。取消、回切 Tesseract 或退出后确认对应 Worker 释放。 |
| E | 在加载大模型或识别期间关闭独显。确认没有迟到的结果、复制、自动朗读或自动问 AI，主程序响应且操作在文档规定的超时内结束。恢复独显后重新发起。 |

在干净的标准用户环境分别使用 Setup 和完整解压的 Portable 重复。Setup 同时检查从已发布版升级、修复和卸载，确认用户设置、外部 GGUF 与 mmproj 保留，Worker 随安装、升级及卸载处理。
