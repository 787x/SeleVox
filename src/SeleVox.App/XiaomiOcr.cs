using System.Drawing;
using System.Drawing.Imaging;
using SeleVox.Core;

namespace SeleVox.App;

internal sealed record OcrModels(string? Model, string? Projector)
{
    internal static OcrModels From(Settings settings) => new(settings.XiaomiModelPath, settings.XiaomiProjectorPath);

    internal void Validate()
    {
        Check(Model, "语言模型");
        Check(Projector, "视觉投影器 mmproj");

        static void Check(string? path, string label)
        {
            if (path is null || !Path.IsPathFullyQualified(path) || path.Contains('\0') ||
                !string.Equals(Path.GetExtension(path), ".gguf", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new UserFeedbackException($"找不到有效的{label} GGUF，请重新选择文件并检查磁盘是否可用。");
        }
    }
}

internal sealed class XiaomiOcr(Func<OcrWorker>? start = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private OcrWorker? worker;
    private OcrModels? loaded;

    internal Task<CapturedText> RecognizeAsync(Bitmap image, OcrModels models, CancellationToken token) =>
        RunAsync(ct => RecognizeCoreAsync(image, models, ct), token);

    internal Task TestAsync(OcrModels models, CancellationToken token) => RunAsync(async ct =>
    {
        var alreadyLoaded = loaded == models;
        var exit = OcrWorkerExit.Clean;
        try
        {
            using var image = new Bitmap(640, 128, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(image))
            using (var font = new Font("Arial", 42, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                graphics.Clear(Color.White);
                graphics.DrawString("SeleVox OCR 123", font, Brushes.Black, 24, 32);
            }
            var result = await RecognizeCoreAsync(image, models, ct).ConfigureAwait(false);
            if (!string.Equals(string.Concat(result.Text.Where(c => !char.IsWhiteSpace(c))), "SeleVoxOCR123", StringComparison.OrdinalIgnoreCase))
                throw new UserFeedbackException("模型未正确识别测试图片，请核对语言模型与 mmproj 是否配对。");
        }
        finally
        {
            if (!alreadyLoaded && loaded == models)
                exit = await ReleaseAsync().ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        if (exit == OcrWorkerExit.Abnormal)
            throw new UserFeedbackException("Xiaomi OCR Worker 在释放测试模型时异常退出，请重试。");
        if (exit == OcrWorkerExit.Forced)
            throw new UserFeedbackException("Xiaomi OCR Worker 释放测试模型超时，已强制关闭，请重试。");
        return true;
    }, token);

    internal async Task RetireAsync(OcrModels? keep)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (keep is null || loaded != keep) await ReleaseAsync().ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal async Task ShutdownAsync()
    {
        shutdown.Cancel();
        await RetireAsync(null).ConfigureAwait(false);
    }

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown.Token);
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var result = await Task.Run(() => work(linked.Token), linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            return result;
        }
        finally { gate.Release(); }
    }

    private async Task<CapturedText> RecognizeCoreAsync(Bitmap bitmap, OcrModels models, CancellationToken token)
    {
        models.Validate();
        var rgb = OcrRgb24.FromBitmap(bitmap);
        await EnsureModelAsync(models, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        (int Status, string Text) result;
        try { result = await worker!.RecognizeAsync(rgb, token).ConfigureAwait(false); }
        catch
        {
            await ReleaseAsync(graceful: false).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw;
        }

        // A returned cancellation leaves the ABI handle idle. Device/inference
        // failures can leave CUDA state stale, so retire before the next request.
        if (result.Status is 2 or 6 or 7 or 9 or 10 or 13)
            await ReleaseAsync(graceful: false).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        CheckStatus(result.Status);
        var text = result.Text.ReplaceLineEndings("\n").Trim();
        if (string.IsNullOrWhiteSpace(text))
            throw new UserFeedbackException("未识别到文字，请框选清晰的文字后重试。");
        return new CapturedText(text, TextSource.ScreenOcr);
    }

    private async Task EnsureModelAsync(OcrModels models, CancellationToken token)
    {
        if (loaded == models && worker!.IsAlive) return;
        await ReleaseAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        worker = start is null
            ? new OcrWorker(Path.Combine(AppContext.BaseDirectory, "OcrCuda", OcrWorker.FileName))
            : start();
        try
        {
            await worker.OpenAsync(token).ConfigureAwait(false);
            var status = await worker.LoadAsync(models, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            CheckStatus(status);
            loaded = models;
        }
        catch
        {
            await ReleaseAsync(graceful: false).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw;
        }
    }

    private async Task<OcrWorkerExit> ReleaseAsync(bool graceful = true)
    {
        loaded = null;
        if (worker is null) return OcrWorkerExit.Clean;
        var exit = await worker.StopAsync(graceful).ConfigureAwait(false);
        if (exit == OcrWorkerExit.Pending)
            throw new UserFeedbackException("Xiaomi OCR Worker 尚未退出，请稍后重试。");
        worker = null;
        return exit;
    }


    internal static void CheckStatus(int status)
    {
        if (status == 0) return;
        if (status == 8) throw new OperationCanceledException();
        throw new UserFeedbackException(status switch
        {
            1 => "Xiaomi OCR 图像或模型参数无效。",
            2 => "Xiaomi OCR 模型实例已失效，请重试。",
            3 => "无法读取 Xiaomi OCR 语言 GGUF，请检查文件和磁盘。",
            4 => "语言 GGUF 架构不兼容，请选择 Xiaomi-OCR-0 语言模型。",
            5 => "视觉投影器 mmproj 无效或不兼容，请选择配套文件。",
            6 => "CUDA 不可用，请检查 NVIDIA GPU 和驱动。",
            7 => "显存不足，请释放显存或使用兼容的较小 GGUF。",
            9 => "Xiaomi OCR 推理失败，请核对模型配对和 NVIDIA 驱动。",
            10 => "Xiaomi OCR 实例忙，请稍后重试。",
            11 => "超出 Xiaomi OCR 上下文或输出预算，请缩小框选区域。",
            12 => "系统内存不足，请关闭其他程序后重试。",
            13 => "CUDA 初始化失败或设备上下文已失效，请检查 NVIDIA 驱动后重试。",
            _ => $"Xiaomi OCR 返回未知错误（{status}）。"
        });
    }
}
