using System.Windows;
using System.Windows.Controls;
using SeleVox.Core;

namespace SeleVox.App;

public partial class MainWindow
{
    private CancellationTokenSource? ocrModelTest;
    private OcrModels? verifiedOcrModels;
    private CancellationTokenSource? gpuStatusRead;
    internal Func<CancellationToken, Task<GpuMode>>? ReadOcrGpuMode { get; init; }
    internal Func<OcrModels, CancellationToken, Action<string>, Task>? TestXiaomiOcr { get; init; }

    private void InitializeOcrSettings(Settings settings)
    {
        XiaomiModelPath.Text = settings.XiaomiModelPath ?? "";
        XiaomiProjectorPath.Text = settings.XiaomiProjectorPath ?? "";
        OcrEngineChoice.SelectedIndex = (int)settings.OcrEngine;
        OcrGpuPolicyChoice.SelectedIndex = (int)settings.OcrGpuPolicy;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                CancelOcrModelTest();
                CancelGpuModeRefresh();
            }
            else _ = RefreshOcrGpuModeAsync();
        };
        Activated += (_, _) => _ = RefreshOcrGpuModeAsync();
    }

    private OcrModels CandidateModels() => new(XiaomiModelPath.Text.Trim(), XiaomiProjectorPath.Text.Trim());

    private void OcrEngine_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (XiaomiModelsPanel is null || OcrLanguageChoice is null) return;
        var useXiaomi = OcrEngineChoice.SelectedIndex == (int)OcrEngine.XiaomiCuda;
        XiaomiModelsPanel.Visibility = useXiaomi ? Visibility.Visible : Visibility.Collapsed;
        OcrLanguageChoice.IsEnabled = !useXiaomi;
        if (!useXiaomi)
        {
            ResetOcrTest();
            CancelGpuModeRefresh();
        }
        else _ = RefreshOcrGpuModeAsync();
    }

    internal void CancelOcrModelTest()
    {
        if (ocrModelTest is not null) ResetOcrTest();
    }

    internal void RememberOcrGpuPolicy()
    {
        savedSettings = savedSettings with { OcrGpuPolicy = OcrGpuPolicy.Automatic };
        OcrGpuPolicyChoice.SelectedIndex = (int)OcrGpuPolicy.Automatic;
    }

    private OcrGpuPolicy SelectedOcrGpuPolicy() =>
        XiaomiModelsPanel.Visibility == Visibility.Visible && OcrGpuPolicyChoice.Visibility == Visibility.Visible && OcrGpuPolicyChoice.SelectedIndex >= 0
            ? (OcrGpuPolicy)OcrGpuPolicyChoice.SelectedIndex : savedSettings.OcrGpuPolicy;

    private void CancelGpuModeRefresh()
    {
        var current = gpuStatusRead;
        gpuStatusRead = null;
        current?.Cancel();
    }

    private async Task RefreshOcrGpuModeAsync()
    {
        if (gpuStatusRead is not null || !IsVisible || OcrEngineChoice.SelectedIndex != (int)OcrEngine.XiaomiCuda ||
            ReadOcrGpuMode is not { } read) return;
        using var request = new CancellationTokenSource();
        gpuStatusRead = request;
        try
        {
            var mode = await read(request.Token);
            if (!ReferenceEquals(gpuStatusRead, request)) return;
            OcrGpuPolicyChoice.Visibility = mode is GpuMode.Eco or GpuMode.Standard or GpuMode.Ultimate
                ? Visibility.Visible : Visibility.Collapsed;
            OcrGpuStatus.Text = mode switch
            {
                GpuMode.Eco => "支持切换 · 当前为集显（Eco）",
                GpuMode.Standard => "支持切换 · 当前为标准（Standard）",
                GpuMode.Ultimate => "支持切换 · 当前为独显直连（Ultimate）",
                GpuMode.AccessDenied => "当前用户无权访问 ASUS 显卡控制接口。可手动切换后重试。",
                GpuMode.TimedOut => "读取 ASUS 显卡模式超时。固件返回后可重新打开设置刷新。",
                GpuMode.Unknown => "无法确认当前显卡模式。可手动切换后重试。",
                _ => "未检测到兼容的 ASUS NVIDIA 双显卡模式控制。"
            };
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(gpuStatusRead, request)) gpuStatusRead = null;
        }
    }

    private void OcrPath_Changed(object sender, TextChangedEventArgs e) => ResetOcrTest();

    private void ResetOcrTest()
    {
        verifiedOcrModels = null;
        ocrModelTest?.Cancel();
        ocrModelTest = null;
        if (OcrModelStatus is not null) OcrModelStatus.Text = "";
        if (TestOcrModel is not null) TestOcrModel.IsEnabled = true;
    }

    private void BrowseOcrModel_Click(object sender, RoutedEventArgs e) => BrowseOcrFile(XiaomiModelPath);
    private void BrowseOcrProjector_Click(object sender, RoutedEventArgs e) => BrowseOcrFile(XiaomiProjectorPath);

    private void BrowseOcrFile(TextBox target)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "GGUF 模型 (*.gguf)|*.gguf", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) target.Text = dialog.FileName;
    }

    private async void TestOcrModel_Click(object sender, RoutedEventArgs e)
    {
        if (ocrModelTest is not null || TestXiaomiOcr is null) return;
        using var test = new CancellationTokenSource();
        ocrModelTest = test;
        verifiedOcrModels = null;
        TestOcrModel.IsEnabled = false;
        OcrModelStatus.Text = "正在加载模型并识别测试图片…";
        var models = CandidateModels();
        try
        {
            await TestXiaomiOcr(models, test.Token, message => _ = Dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(ocrModelTest, test) && !test.IsCancellationRequested) OcrModelStatus.Text = message;
            }));
            if (!ReferenceEquals(ocrModelTest, test)) return;
            verifiedOcrModels = models;
            OcrModelStatus.Text = "测试成功。点击底部“保存设置”启用。";
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(ocrModelTest, test))
                OcrModelStatus.Text = ex switch
                {
                    UserFeedbackException => ex.Message,
                    OperationCanceledException => "模型测试已取消。",
                    _ => "模型测试失败，请检查模型文件、CUDA 运行时和驱动。"
                };
        }
        finally
        {
            if (ReferenceEquals(ocrModelTest, test))
            {
                ocrModelTest = null;
                TestOcrModel.IsEnabled = true;
                _ = RefreshOcrGpuModeAsync();
            }
        }
    }
}
