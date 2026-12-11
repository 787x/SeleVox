# Xiaomi-OCR-0 原生 CUDA 组件

SeleVox 默认使用 Tesseract。开发构建可通过本地 Windows x64 CUDA 运行时启用 Xiaomi-OCR-0。原生组件编译和 ABI 自检无需模型文件或物理 GPU。

## 构建和运行

在 x64 Visual Studio Developer PowerShell 中运行。需要 MSVC C++ 工具链及 Windows SDK、PowerShell 7.2+、CMake 3.25+、Ninja、Git，以及与 MSVC 匹配的 NVIDIA CUDA Toolkit。默认 GPU 架构列表为 86、89、120，其中 Blackwell 需要 CUDA 12.8 或以上。可用 `-CudaArchitectures` 指定目标。首次配置通过 Git 获取固定源码。

```powershell
./scripts/Build-OcrCuda.ps1 -CudaArchitectures 120
./scripts/New-OcrCudaFixtures.ps1
$exe = './artifacts/ocr-cuda/bin/selevox_ocr_test.exe'
$model = 'D:/Models/语言 模型.gguf'
$mmproj = 'D:/Projectors/视觉.gguf'
& $exe $model $mmproj ./artifacts/ocr-fixtures/mixed.png
$fixtures = @('mixed', 'code', 'small', 'blank') | ForEach-Object { "./artifacts/ocr-fixtures/$_.png" }
& $exe --verify $model $mmproj @fixtures
```

普通测试模式把 OCR UTF-8 文本写到 stdout，耗时和错误写到 stderr。测试程序使用 Windows Imaging Component 将第一帧解码为 RGB24。验证模式读取每张图片对应的 UTF-8 `.png.txt`，忽略 ASCII 空白后比较全部文本，可检测额外说明、重复及截断。可设置 `SELEVOX_OCR_GPU_DIAGNOSTICS=1` 输出 CUDA 放置与缓冲区摘要。

默认启用的 `BUILD_TESTING` 还会构建 `selevox_ocr_concurrency.exe`。用上述 `--verify` 参数运行该程序，第一个样本须包含文字。该程序编译同一份 ABI 实现，在输出提交前通过私有测试同步点暂停工作线程，检查重入、销毁、取消和重试。发布 DLL 不含测试同步点。

## 接入桌面开发构建

完成原生构建后，在仓库根目录运行。将 `-CudaBin` 指向构建 DLL 时使用的 Toolkit 的 CUDA DLL 目录。

```powershell
dotnet build SeleVox.slnx -c Release
$app = './src/SeleVox.App/bin/Release/net10.0-windows10.0.26100.0'
$test = './tests/SeleVox.Tests/bin/Release/net10.0-windows10.0.26100.0'
$cuda = Join-Path $env:CUDA_PATH 'bin/x64'
foreach ($output in @($app, $test)) {
    ./scripts/Prepare-OcrCudaDev.ps1 -NativeBin ./artifacts/ocr-cuda/bin -CudaBin $cuda -AppOutput $output
}
& "$app/SeleVox.App.exe"
```

脚本将 `selevox_ocr_worker.exe`、`selevox_ocr.dll`、应用本地 VC++ 运行库和 CUDA 依赖复制到输出目录的 `OcrCuda` 子目录。默认依赖适用于下文的 CUDA 13.4 构建。其他构建可用 `dumpbin /dependents` 检查传递依赖，再通过 `-CudaDependencies` 指定文件名。Setup 和 Portable ZIP 共用同一目录，用户只需兼容的 NVIDIA 驱动。

## Worker、GPU 恢复与取消

WPF 主进程在首次 Xiaomi 模型测试或识别时启动 Windows x64 原生 Worker。默认 Tesseract 路径无需启动 Worker。Worker 加载同目录的 ABI 2 DLL，维护一个模型句柄，负责模型加载、推理、取消和释放。同一模型组合的连续识别复用已加载的模型。窗口关闭会取消进行中的模型测试，切换已保存的模型或引擎会释放旧模型。

父子进程通过私有的重定向二进制管道传输 UTF-8 路径、紧密排列的 RGB24 和 UTF-8 结果。IPC 协议版本为 2。每帧使用 20 字节小端头，包含 32 位魔数 `0x584f5653`、协议版本、操作码、非零请求编号和载荷长度。操作码 1 至 5 分别是握手、加载、识别、取消和探测。加载和探测载荷都是以 NUL 分隔的两个 UTF-8 路径。取消载荷为空，复用活动请求编号。响应保留请求编号，操作码置最高位，载荷以 32 位状态开头。图像载荷以宽、高和 stride 开头，最长边 8192、总面积 32 Mi 像素，stride 必须等于宽乘 3。结果正文上限为 1 MiB。截图和结果通过管道传输，原生日志输出被丢弃。

设备不可用、CUDA 初始化或上下文失效、显存不足、模型错误、进程异常退出、通信或运行时问题和超时分别有提示。Worker 在每次识别前检查 CUDA 设备，设备错误或异常退出会使当前 Worker 失效。恢复独显后，再次点击“测试模型”或重新框选即可请求启动新 Worker。已保存的引擎和模型路径继续生效。失败的请求结束后由用户重新发起。

Worker 在推理运行时接收按请求编号匹配的取消，在 ABI 调用入口前后尝试 `ocr_cancel`。安全返回的推理可以复用模型。加载、IPC 或推理卡住时，取消最多等待约 2 秒，再终止 Worker。握手、加载和推理的等待上限分别为 15 秒、3 分钟和 2 分钟，另有进程回收时间。旧进程确认退出后才允许启动新进程。识别与销毁串行，取消、替换或退出后丢弃迟到结果及其自动动作。Windows Job Object 在主进程异常退出时回收 Worker。

临时模型测试还要确认 Worker 完成释放并以退出码 0 结束。等待正常释放最多 3 秒，之后由 Job Object 强制结束，并等待最多 2 秒确认退出。异常退出、释放超时和进程尚未回收分别有提示。收到一半响应后断开属于连接中断。只有收到内容不合法的协议数据时才报告协议错误。

在设置页选择 Xiaomi-OCR-0，通过两个“浏览”按钮分别指定语言模型和 mmproj。模型由用户自行下载，文件名无需包含精度标识。测试会对固定的合成文字图片执行一次实际识别。测试通过后点击“保存设置”。程序启动时不加载模型。截图 OCR 首次使用时才加载，同一组合后续截图复用实例。测试另一组模型会释放已缓存的实例，为候选模型腾出显存。测试结束后候选实例会释放，下一次截图按已保存设置重新加载。

### 桌面验收

1. 启动开发构建，确认默认 Tesseract 可以框选识别。选择 BF16 语言 GGUF 和配套 mmproj，路径可包含中文及空格。点击测试，确认窗口可操作，测试成功后保存。
2. 打开 `scripts/New-OcrCudaFixtures.ps1` 生成的混排样例图片，按 `Ctrl+Alt+O` 框选。确认中英文结果及编辑、复制、朗读、问 AI 按钮。重复框选以验证复用。
3. 用 Q4_K_M 语言模型重复测试、保存和识别。推理中按 `Ctrl+Alt+X`，确认取消后没有新结果或自动动作。再框选，确认可正常识别。
4. 更换为错误文件、缺失投影器，并在隐藏 GPU 的新进程中分别测试，确认错误提示及原生效设置。切回 Tesseract，验证仍能识别且已保存路径仍在。测试期间退出，确认 Worker 在有限时间内结束。
5. 可通过真实 GPU 自动化测试重复设置页、模型测试、保存、混排识别和回切检查。将四个路径替换为本地文件，使用与应用一致的依赖。

```powershell
$env:SELEVOX_XIAOMI_GPU_TESTS = '1'
$env:SELEVOX_XIAOMI_BF16 = 'D:/Models/BF16 语言.gguf'
$env:SELEVOX_XIAOMI_Q4 = 'D:/Models/Q4_K_M 语言.gguf'
$env:SELEVOX_XIAOMI_MMPROJ = 'D:/Projectors/视觉.gguf'
$env:SELEVOX_XIAOMI_FIXTURE = (Resolve-Path './artifacts/ocr-fixtures/mixed.png').Path
dotnet test tests/SeleVox.Tests -c Release --no-build --filter 'FullyQualifiedName~RealSettingsTestAndMixedTextRecognition'
# 模拟第一个 Worker 看不到设备，然后以新的 Worker 验证恢复。
$env:CUDA_VISIBLE_DEVICES = '-1'
dotnet test tests/SeleVox.Tests -c Release --no-build --filter 'FullyQualifiedName~RealSettingsTestAndMixedTextRecognition'
Remove-Item Env:CUDA_VISIBLE_DEVICES
```

## CUDA 显卡自动管理

仅在实际执行 Xiaomi 模型测试或完成屏幕框选后触发。初次使用和旧配置默认为「询问是否切换到标准模式」。用户可保存「自动切换到标准模式」或「不切换」。确认框的「以后需要 CUDA 时自动切换」默认不勾选，确认时只立即保存这一项策略。模型测试使用候选文件，硬件授权始终取自已保存策略。

支持范围为能通过 ATKACPI 读到有效 GPU Eco/MUX 状态、且 Windows 保留了内置 ASUS NVIDIA PCI 显示适配器与 Intel/AMD 显示适配器记录的 ASUS 混合显卡设备。Eco 可以隐藏已安装的 NVIDIA 设备。全新系统若尚未安装独显驱动、PCI 设备记录不可访问、固件端点无法确定或当前用户无权访问接口，需手动切换后重试。台式机和其他设备仍可直接使用兼容的 CUDA 运行时。实机验证见 [PR 40 验证记录](../verification/OcrCudaGpuManagement.md)。

SeleVox 仅请求退出 Eco。每次复用已加载 Worker 前先读取显卡模式。确认外部已切至 Eco 时，会先回收旧 Worker，再用新 Worker 探测 CUDA，按已保存策略继续处理原截图或测试图片。模式未知、无法读取或读取超时时，现有 Worker 仍可正常处理请求。检查后若推理报告设备不可用或失效，且此时确认处于 Eco，可用原图重新探测并恢复一次。普通推理错误、进程崩溃和推理超时保留原反馈。

设置页和 OCR 共用同一条 ACPI 访问通道。每次读状态最多等待 1 秒，包括等候上一条指令。切换前复查与固件写入合计最多等待 20 秒，并受约 30 秒的整体恢复预算约束。预算还包含初次探测、轮询、CUDA 就绪和 Worker 回收，用户确认、模型加载及正常推理另计。超时或取消会结束当前等待。底层指令若仍在运行，它会继续占用访问通道，直到真正返回。迟到结果不会触发后续写入。已经送达的切换指令可能完成，OCR 不会自动切回 Eco。

切换可能增加耗电或造成短暂闪屏。驱动恢复较慢时，可在独显可用后重试。若 G-Helper 或 Armoury Crate 的策略重新关闭独显，本次任务不会反复开启。Standard 和 Ultimate 模式均不修改 MUX。SeleVox 不需要 G-Helper，无需提升整个进程权限。

### ASUS 控制代码来源

ASUS ACPI 调用和显卡状态约定由 Serge 与贡献者的 G-Helper 改编，参考提交 `f4b1435fecdee4b6bf4e9c0efa1d25944a8237b6` 的 `AsusACPI.cs`、`GPUModeControl.cs` 与 `AppConfig.cs`。复用范围包括 ATKACPI 请求布局、DSTS/DEVS 方法、Eco/MUX 端点及按机型系列选取端点的规则。SeleVox 增加了 Win32 返回长度及权限检查、PCI 设备验证、单向写入边界和独立 CUDA 就绪等待。代码以 GPL-3.0 发布，许可全文随项目提供。[上游源码](https://github.com/seerge/g-helper/tree/f4b1435fecdee4b6bf4e9c0efa1d25944a8237b6/app) · [GPL-3.0](../LICENSE)

## 模型和预算

固定 [llama.cpp b10568](https://github.com/ggml-org/llama.cpp/tree/873e5d8e39feb34a376e0efd01bf3f665dfffeb5)，提交 `873e5d8e39feb34a376e0efd01bf3f665dfffeb5`。[社区转换说明](https://github.com/xzl01/Xiaomi-OCR-0-GGUF) 使用了该标签，且该提交的 libmtmd 支持显式指定 CUDA 设备。使用 [小米官方纯文本提示与非思考配置](https://github.com/xiaomi-research/Xiaomi-OCR-0/blob/main/evaluation_pipeline/e2e_img2md.py)，按已验证的 Qwen3.5 对话前缀和贪心解码生成。换行保真度取决于模型。

语言 GGUF 元数据须为 `qwen35`，视觉 GGUF 须为 `clip` 和 `qwen3vl_merger`。权重精度由 llama.cpp 读取。具体权重是否配对仍需通过真实视觉推理确认。两个 UTF-8 文件路径独立传入。

CUDA0 用于语言层、视觉计算及 KV 缓存卸载。上游调度器仍可用 CPU 完成图像预处理、分词及少量算子。默认上下文 8192 token、视觉上限 4096 token、输出预算 3072 token。libmtmd 处理视觉缩放和位置编码。输入最长边 8192 像素、总面积最多 32 Mi 像素。纯色图片返回空文本。超过 token 预算返回 `OCR_LIMIT`，取消和错误均丢弃部分文本。

## 原生 ABI 2

[C 头文件](../src/SeleVox.Ocr.Native/ocr.h) 定义 8 个 cdecl 函数。ABI 2 保留已有签名、布局和状态值。新增 `ocr_probe` 读取 GGUF 元数据并检查 CUDA 设备、上下文及显存，无需加载权重。状态 13 表示驱动或上下文初始化失败，状态 14 表示探测时未发现 CUDA 设备。旧版 Worker、DLL 和新版组件必须成套更新。两个结构体使用默认 x64 顺序布局和对齐，options 为 32 字节，image 为 40 字节。填入实际结构大小及 ABI 版本，选项的 token 字段传 0 采用默认值。模型路径为 NUL 结尾 UTF-8，创建返回后即可释放路径缓冲区。

Worker 同步调用 `ocr_create` 和 `ocr_recognize`。识别返回前调用方保留 RGB24 缓冲区。成功输出由调用方用 `ocr_free_text` 释放，失败输出指针为零。调用方可使用 `ocr_error_message` 读取静态说明。

`ocr_cancel` 支持跨线程调用，句柄空闲时为无操作。识别及输出准备期间再次识别或销毁返回 `OCR_BUSY`。识别调用返回后可安全销毁句柄。CUDA 驱动和上游断言仍可能终止 Worker，主进程收到连接断开后报告错误。

## DLL 布局及许可证

`artifacts/ocr-cuda/bin` 生成 Worker、`selevox_ocr.dll` 和测试程序。llama、mtmd、ggml 和 ggml-cuda 作为静态库链接。CMake 使用 `CUDA::cudart`，其在实测 Windows CUDA 13.4.59 工具链中指向 `lib/x64/cudart.lib`。该库含所用 CUDA Runtime 函数的对象定义，实测引擎及两级 cuBLAS DLL 的导入表无 `cudart64_13.dll`。此结果适用于该工具链产物，换用 Toolkit 或构建选项时应重新检查。

PR36 使用 NVIDIA CUDA 13.4 Update 1 官方归档，nvcc 13.4.59，cuBLAS 13.7.0.27，生成 Windows x64 Release。输入架构为 86、89、120。固定的 GGML 将 120 改写为架构专用的 120a，实际生成 sm_86、sm_89、sm_120a 及对应的 PTX。120a 代码不提供跨架构向前兼容。验收以适配该 GPU 的 NVIDIA R615 或更新驱动为基线。较旧 13.x 兼容驱动未纳入验收范围。参见 [NVIDIA 13.4 驱动分支说明](https://docs.nvidia.com/cuda/cuda-toolkit-release-notes/index.html)。精度支持取决于 GGUF 和固定 llama.cpp 版本。发布目录包含引擎、cuBLAS/cuBLASLt、应用本地 VC++ x64 运行库和许可证。

Worker 以绝对路径调用 `LoadLibraryExW`，依赖搜索标志为 `LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32`。因此应用根目录和 PATH 中的 DLL 不能作为部署依赖来源。Windows 的 KnownDLL、API set 及已加载模块解析仍适用。实测引擎导入 `MSVCP140.dll`、`VCRUNTIME140.dll`、`VCRUNTIME140_1.dll`，以及 Windows 自带的 UCRT API set、`KERNEL32.dll` 和 `ADVAPI32.dll`。候选包在 OcrCuda 中附带与 Tesseract 同源的 VC++ x64 运行库。CUDA 驱动由目标机安装。缺少导入 DLL 时 Windows 加载器先报错，ABI 尚未执行。

llama.cpp 和 GGML 使用 [MIT 许可](https://github.com/ggml-org/llama.cpp/blob/873e5d8e39feb34a376e0efd01bf3f665dfffeb5/LICENSE)。候选包保留上游许可证及 NVIDIA 组件许可证。CUDA Runtime 与 cuBLAS 的再分发受 [NVIDIA CUDA EULA 附件 A](https://docs.nvidia.com/cuda/eula/index.html) 约束，需按实际 Toolkit 版本核对再分发组件与声明。终端用户无需安装 Toolkit。

底层库返回的可识别 CUDA 分配失败映射为 `OCR_VRAM`。CUDA 驱动级错误和上游断言仍可能终止进程。模型应来自可信来源。当前 Worker 的故障、实机与发行验证见 [Worker 验证记录](../verification/OcrCudaWorker.md)。早期原生组件验证见 [PR34 验证记录](../verification/PR34-OcrCuda.md)。
