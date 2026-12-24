# PR #41 · SeleVox 主界面 UI 重构完成总结（Walkthrough）

- **关联 PR**：[#41](https://github.com/787x/SeleVox/pull/41)（分支 `ui/main-window-navigation`）
- **对应设计方案**：[PR41-Implementation-Plan.md](PR41-Implementation-Plan.md)

## 实际修改

- **[MainWindow.xaml](../src/SeleVox.App/MainWindow.xaml)**
  - 将原先单列超长平铺的设置项重构为 **顶部固定栏 + 左侧 5 分类导航栏 + 右侧独立滚动卡片区 + 底部固定控制与提示栏**，默认窗口尺寸调整为 `880×700`（保留 `MinWidth="500"`）。
  - 5 个分类分区：**语音与播放**（默认首页，含 5 种 TTS Provider 面板与播放参数）、**AI 问答**、**屏幕 OCR**、**音频设备**（多设备输出 + 虚拟麦克风）、**自动化与常规**（Auto Speak/Ask、应用白名单、开机启动）。
  - 新增纯 WPF 卡片容器、左侧导航高亮样式、主/次按钮样式及自动换行标签样式，不引入第三方 UI 依赖。
  - 将 `Notice` 从滚动区最底部移至底部固定栏的 `NoticeBanner` 提示条（无消息时自动折叠，有消息时高亮可见）。
  - 保留全部既有 `x:Name`、控件类型（如 `LlmPanel` 仍为 `Expander`、`VirtualMicGroup` 仍为 `GroupBox`）及底部栏 `Grid.Row="2"` 布局契约。
- **[MainWindow.xaml.cs](../src/SeleVox.App/MainWindow.xaml.cs)**
  - 新增 `NavSection_Checked` 切换右侧 5 个分页的 `Visibility` 并重置滚动位置。
  - 新增 `UpdateNavSummaries()`，在初始化及设置变更时同步左侧导航项的实时摘要（当前 TTS、OCR 引擎、虚拟麦克风及自动化模式）。
  - 更新 `SetNotice` 同步控制 `NoticeBanner` 的显隐。
- **[MainWindow.Ocr.cs](../src/SeleVox.App/MainWindow.Ocr.cs)**
  - 修复 `SelectedOcrGpuPolicy()` 中使用 `IsVisible` 的问题，改为判断 `XiaomiModelsPanel.Visibility == Visibility.Visible && OcrGpuPolicyChoice.Visibility == Visibility.Visible`，确保用户在 OCR 页调整显卡策略后切回其他分页再点“保存设置”不会丢失修改。
- **[MainWindowLayoutTests.cs](../tests/SeleVox.Tests/MainWindowLayoutTests.cs)**
  - 新增离线 WPF 回归测试，覆盖 5 分页切换、`NoticeBanner` 自动显隐、跨分页保存 `OcrGpuPolicyChoice` 及 `500px` 窄屏渲染。

---

## 界面渲染预览

### 1. 语音与播放（默认首页）
![语音与播放](pr41-assets/layout-speech.png)

### 2. AI 问答
![AI 问答](pr41-assets/layout-ai.png)

### 3. 屏幕 OCR
![屏幕 OCR](pr41-assets/layout-ocr.png)

### 4. 音频设备
![音频设备](pr41-assets/layout-audio.png)

### 5. 自动化与常规
![自动化与常规](pr41-assets/layout-auto.png)

### 6. 500px 窄屏与底部 Notice 提示条
![500px 窄屏与底部 Notice 提示条](pr41-assets/layout-narrow-500.png)

---

## 验证结果

| 验证项 | 命令 / 方式 | 结果 |
| :--- | :--- | :--- |
| Release 全量构建 | `dotnet build SeleVox.slnx -c Release --nologo` | 通过（0 警告、0 错误） |
| 离线自动化测试（含全部 `MainWindow` 离线窗口测试及新增 `MainWindowLayoutTests`） | `dotnet test tests\SeleVox.Tests\SeleVox.Tests.csproj -c Release --no-build --no-restore --filter "Category=Offline&Category!=WindowsCredentials"` | 通过：**576 通过，0 失败，1 跳过**（实机 VB-CABLE 录音测试） |
| 全量 `*WindowTests` + `MainWindowLayoutTests`（含渲染） | `dotnet test ... --filter "FullyQualifiedName~WindowTests\|FullyQualifiedName~MainWindowLayoutTests"` | 通过：**62 通过，0 失败，2 跳过**（需真实 Xiaomi GGUF 模型 / VB-CABLE 硬件的测试） |
| 视觉截图审查 | 导出并检查 5 分页 + 500px 窄屏渲染图 | 已验证布局、卡片间距与文字自动换行正常 |
