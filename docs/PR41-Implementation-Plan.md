# PR #41 · SeleVox 主界面 UI 整理与易用性重构方案（Implementation Plan）

- **关联 PR**：[#41](https://github.com/787x/SeleVox/pull/41)（分支 `ui/main-window-navigation`）

## 目标与现状分析

原 [MainWindow.xaml](../src/SeleVox.App/MainWindow.xaml)（默认 `620×820`）将 **OCR、5 种 TTS Provider、AI 问答（LLM）、播放参数、多设备音频输出、虚拟麦克风、自动朗读/问答与白名单** 全部平铺在单一 `ScrollViewer` 中，存在以下主要体验问题：

1. **信息密度失衡与频繁长距离滚动**：主界面长达约 5～6 屏，高频项（切换语音、调节语速/音量、切换 Auto Speak / Auto Ask）与低频项（API Key、GGUF 路径、System Prompt、虚拟麦克风配对）混杂在同一竖列中。
2. **反馈信息 `Notice` 易被卷出视野**：`Notice` 原位于滚动区最底部，用户在页面上部保存 Key、测试模型或触发校验提示时，往往看不到反馈文本。
3. **缺少分组层次与扫描路径**：所有控件直接平铺在浅灰背景上，除 `LlmPanel`（默认展开）与 `VirtualMicGroup` 外缺乏卡片容器和视觉分隔，且按钮排布偏紧。

本次重构的目标是在**不改变任何现有业务逻辑、安全授权语义、配置格式及已发布测试契约**的前提下，将主界面整理为清晰的**分区导航 + 卡片式设置界面**，让高频操作触手可及、低频配置各归其位。

---

## 整体信息架构设计

```mermaid
flowchart TB
    Header["顶部固定栏：SeleVox 标题 + 快捷键速览（朗读/问AI/OCR） | 右侧：音频生成 · 服务检测"]
    Body["主体区（两栏布局）"]
    Nav["左侧导航栏（5 个分类 + 实时摘要）"]
    Content["右侧独立滚动卡片区（按导航切换显示）"]
    Footer["底部固定栏：Notice 提示条 + ProviderSaveHint + 运行状态 | 暂停/继续 · 停止 · 退出 | 保存设置（主按钮）"]

    Header --> Body --> Footer
    Body --- Nav
    Body --- Content

    Nav --> P1["1. 语音与播放（默认首页）"]
    Nav --> P2["2. AI 问答"]
    Nav --> P3["3. 屏幕 OCR"]
    Nav --> P4["4. 音频设备"]
    Nav --> P5["5. 自动化与常规"]
```

### 5 个分类的详细归类与卡片划分

| 导航分类 | 卡片分组 | 包含的现有功能（100% 保留） |
| :--- | :--- | :--- |
| **1. 语音与播放**<br>（默认首页） | **TTS 语音引擎**卡片<br>**播放参数**卡片 | • `Provider` 下拉与 5 个互斥 Provider 面板（`LocalPanel` / `AzurePanel` / `EdgePanel` / `MiMoPanel` / `OpenAiPanel`，各自内联 `检测` 链接保持原位）<br>• 语速（`Rate`）、音量（`Volume`）、起始静音（`StartupSilence`）及说明 |
| **2. AI 问答** | **服务与凭据**卡片<br>**Prompt 预设**卡片<br>**回答行为与授权**卡片 | • 保留 `Expander x:Name="LlmPanel"`（默认展开，视觉上融入卡片风格以兼容现有测试）<br>• `LlmBaseUrl`、`LlmModel`、`LlmKey` 与 `LlmDiagnosticLink`<br>• `PromptChoice`、`PromptName`、自定义预设增删改、`LlmSystemPrompt`<br>• `LlmStreaming`、`LlmAutoRead`、`LlmReadingStrategy`、Thinking 协议、`AutomaticLlm` 独立授权 |
| **3. 屏幕 OCR** | **识别引擎与语言**卡片<br>**识别后动作与授权**卡片 | • `OcrEngineChoice`（Tesseract / Xiaomi-OCR-0）、`XiaomiModelsPanel`（GGUF 路径、CUDA 显卡管理、测试模型）、`OcrLanguageChoice`<br>• `OcrActionChoice`、`CopyOcrResult`、`CopyOcrAiAnswer`、`OcrLlmConsent`、`OcrActionStatus` |
| **4. 音频设备** | **播放输出设备**卡片<br>**虚拟麦克风（VB-CABLE）**卡片 | • `Outputs` 多选列表、`OutputSaveHint`、刷新按钮与回退说明<br>• 保留 `GroupBox x:Name="VirtualMicGroup"`（Render/Capture 配对、状态、扫描与 3 秒录音验证） |
| **5. 自动化与常规** | **自动触发开关**卡片<br>**应用白名单**卡片<br>**系统启动**卡片 | • `AutoSpeak`、`AutomaticReadDelay`、`AutoAsk`<br>• `Rules` 列表、`AddApplication`、移除规则、`AutomaticStatus`<br>• `AutoStart`（登录 Windows 时启动） |

### 顶部栏与底部固定栏优化

- **顶部栏（固定可见）**：
  - 左侧：标题 `SeleVox` + 一行清晰快捷键速览：`Ctrl+Alt+R` 朗读 · `Ctrl+Alt+A` 问 AI · `Ctrl+Alt+O` OCR。
  - 右侧：将 `音频生成` 入口与 `服务检测` 放在一起，使顶部作为“工作台/工具入口”，底部专注“播放控制与保存”。
- **底部栏（固定可见）**：
  - **将 `Notice` 从滚动区移至底部固定栏**（无内容时自动折叠，不占高度；有提示时以浅琥珀色提示条高亮显示），确保在任何分页操作后都能第一时间看到保存、校验或错误反馈。
  - `ProviderSaveHint` 与 `StatusText` 清晰分层。
  - 左侧：`暂停 / 继续`、`停止`、`退出`；右侧：突出主色调样式的 `保存设置` 按钮；底部一行保留 `Ctrl+Alt+P` / `Ctrl+Alt+X` 与托盘驻留说明。

---

## 技术实现细节与兼容性保障

经全面排查 `src/SeleVox.App/MainWindow*.cs` 及全部 11 个实例化 `MainWindow` 的测试文件，以下 4 项关键兼容性约束在实现中严格保证：

1. **保留全部既有 `x:Name` 与控件类型**：
   - `LlmPanel` 保持为 `Expander`（供 `AiWindowTests` 强转与 `BringIntoView()`）；
   - `VirtualMicGroup` 保持为 `GroupBox`（供 `VirtualMicrophoneWindowTests` 强转与 `BringIntoView()`）；
   - 所有 6 个内联诊断 `Hyperlink`、所有输入控件、按钮文案及底部 `Grid.Row="2"` 层次契约均保持不变。
2. **使用常驻逻辑树的分页容器切换 `Visibility`**：
   - 右侧 5 个分类页面作为同一 `Grid` 内的 5 个 `ScrollViewer`（通过左侧导航切换 `Visibility.Visible` / `Visibility.Collapsed`），所有控件始终存在于 WPF 逻辑树与 NameScope 中，保证现有测试中的 `window.FindName(...)` 与 `LogicalTreeHelper.GetChildren(...)` 全部兼容。
3. **修复 `OcrGpuPolicyChoice.IsVisible` 跨分页保存隐患**：
   - 原 [MainWindow.Ocr.cs](../src/SeleVox.App/MainWindow.Ocr.cs) 中 `SelectedOcrGpuPolicy()` 判断 `OcrGpuPolicyChoice.IsVisible`，在用户切离 OCR 分页后再点“保存设置”时会返回 `false`。
   - 修复为检查 `XiaomiModelsPanel.Visibility == Visibility.Visible && OcrGpuPolicyChoice.Visibility == Visibility.Visible`，与是否位于当前激活分页解耦。
4. **窄屏（`Width="500"`）适配**：
   - 保留 `MinWidth="500"`，左侧导航栏宽度 `164px`，所有标签启用自动换行，按钮组使用 `WrapPanel`，确保 `500px` 宽时无裁切或文字溢出。

---

## 修改文件清单

- **[MainWindow.xaml](../src/SeleVox.App/MainWindow.xaml)**：重构为顶部栏 + 左侧 5 分类导航 + 右侧卡片分页 + 底部固定控制与 `NoticeBanner` 提示栏，并内置纯 WPF 卡片/按钮/导航样式。
- **[MainWindow.xaml.cs](../src/SeleVox.App/MainWindow.xaml.cs)**：新增 `NavSection_Checked`、`UpdateNavSummaries()` 与 `NoticeBanner` 显隐联动。
- **[MainWindow.Ocr.cs](../src/SeleVox.App/MainWindow.Ocr.cs)**：修复 `SelectedOcrGpuPolicy()` 跨分页保存逻辑。
- **[MainWindowLayoutTests.cs](../tests/SeleVox.Tests/MainWindowLayoutTests.cs)**：新增导航切换、`NoticeBanner` 显隐、跨分页保存与 `500px` 窄屏渲染的离线 WPF 回归测试。

---

## 验证计划

1. 执行 Release 构建与离线测试集（`Category=Offline&Category!=WindowsCredentials`）。
2. 执行全部 `*WindowTests` 与 `MainWindowLayoutTests`，并通过 `SELEVOX_UI_RENDER_DIR` 导出 5 个分页及 `500px` 窄屏的真实渲染截图进行人工视觉审查。
