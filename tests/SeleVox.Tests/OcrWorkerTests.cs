using System.Diagnostics;
using System.Drawing;
using System.Text;
using SeleVox.App;
using SeleVox.Core;

namespace SeleVox.Tests;

public sealed class OcrWorkerFactAttribute : FactAttribute
{
    public OcrWorkerFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SELEVOX_OCR_WORKER_FIXTURE") is null)
            Skip = "Build the native OCR Worker fixture and run Test-OcrWorkerIntegration.ps1.";
    }
}

public sealed class OcrWorkerTheoryAttribute : TheoryAttribute
{
    public OcrWorkerTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("SELEVOX_OCR_WORKER_FIXTURE") is null)
            Skip = "Build the native OCR Worker fixture and run Test-OcrWorkerIntegration.ps1.";
    }
}

[Trait("Category", "OcrWorker")]
public sealed class OcrWorkerTests : IAsyncDisposable
{
    private readonly string scratch = Directory.CreateTempSubdirectory("SeleVox OCR ").FullName;
    private readonly List<Process> children = [];
    private readonly TaskCompletionSource<Process> firstChild = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly XiaomiOcr engine;
    private static string WorkerPath => Environment.GetEnvironmentVariable("SELEVOX_OCR_WORKER_FIXTURE")
        ?? throw new InvalidOperationException("Specify the absolute native Worker fixture path.");

    public OcrWorkerTests() => engine = new XiaomiOcr(StartWorker);

    private OcrWorker StartWorker()
    {
        Assert.All(children, child => Assert.True(child.HasExited));
        var worker = new OcrWorker(WorkerPath, TimeSpan.FromSeconds(5));
        var child = Process.GetProcessById(worker.ProcessId);
        children.Add(child);
        firstChild.TrySetResult(child);
        return worker;
    }

    [OcrWorkerTheory]
    [InlineData(OcrGpuPolicy.Ask, true, false)]
    [InlineData(OcrGpuPolicy.Automatic, true, false)]
    [InlineData(OcrGpuPolicy.Never, false, false)]
    [InlineData(OcrGpuPolicy.Ask, false, false)]
    [InlineData(OcrGpuPolicy.Automatic, true, true)]
    public async Task FirstRequestAfterExternalEcoRetiresCachedWorker(OcrGpuPolicy policy, bool accept, bool modelTest)
    {
        var models = Models("cached-unavailable");
        File.WriteAllText(models.Model!, "1");
        var control = new GpuFixture { Mode = GpuMode.Standard };
        var prompts = 0;
        var original = default(Process);
        control.OnWrite = () =>
        {
            Assert.True(original!.HasExited);
            File.WriteAllText(models.Model!, "1");
        };
        var manager = new OcrGpuManager(control, () => policy, _ =>
        {
            prompts++;
            Assert.True(original!.HasExited);
            Assert.Equal(2, children.Count);
            Assert.All(children, child => Assert.True(child.HasExited));
            return Task.FromResult(accept ? OcrGpuConsent.Continue : OcrGpuConsent.Cancel);
        }, _ => Task.CompletedTask);
        await using var shutdown = new EngineScope(new XiaomiOcr(StartWorker, manager));
        using var image = Pixel(0);
        var expected = await shutdown.Engine.RecognizeAsync(image, models, default);
        original = Assert.Single(children);
        Assert.Equal(expected, await shutdown.Engine.RecognizeAsync(image, models, default));
        Assert.Same(original, Assert.Single(children));

        control.Mode = GpuMode.Eco;
        File.WriteAllText(models.Model!, "0");
        if (modelTest) await shutdown.Engine.TestAsync(models, default);
        else if (accept) Assert.Equal(expected, await shutdown.Engine.RecognizeAsync(image, models, default));
        else if (policy == OcrGpuPolicy.Never)
            await Assert.ThrowsAsync<UserFeedbackException>(() => shutdown.Engine.RecognizeAsync(image, models, default));
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => shutdown.Engine.RecognizeAsync(image, models, default));

        Assert.False(File.Exists(models.Model! + ".stale"));
        Assert.True(original.HasExited);
        Assert.Equal(policy == OcrGpuPolicy.Ask ? 1 : 0, prompts);
        Assert.Equal(accept ? 1 : 0, control.Writes);
        Assert.Equal(accept ? 3 : 2, children.Count);
        Assert.Equal(!accept, children[^1].HasExited);
    }

    [OcrWorkerTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task CachedWorkerContinuesWhenModeDoesNotConfirmEco(int mode)
    {
        var control = new GpuFixture { Mode = (GpuMode)mode };
        var manager = new OcrGpuManager(control, () => OcrGpuPolicy.Ask, _ => throw new InvalidOperationException(), _ => Task.CompletedTask);
        await using var shutdown = new EngineScope(new XiaomiOcr(StartWorker, manager));
        var models = Models("saved");
        using var image = Pixel(0);
        var expected = await shutdown.Engine.RecognizeAsync(image, models, default);
        Assert.Equal(expected, await shutdown.Engine.RecognizeAsync(image, models, default));
        Assert.False(Assert.Single(children).HasExited);
        Assert.Equal(0, control.Writes);
    }

    [OcrWorkerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeviceLossAfterModeCheckRetriesAtMostOnce(bool loseAgain)
    {
        var models = Models("cached-unavailable");
        File.WriteAllText(models.Model!, "1");
        var control = new GpuFixture { Mode = GpuMode.Standard };
        control.OnWrite = () => File.WriteAllText(models.Model!, "1");
        var manager = new OcrGpuManager(control, () => OcrGpuPolicy.Automatic,
            _ => throw new InvalidOperationException(), _ => Task.CompletedTask);
        await using var shutdown = new EngineScope(new XiaomiOcr(StartWorker, manager));
        using var image = Pixel(0);
        var expected = await shutdown.Engine.RecognizeAsync(image, models, default);
        var original = Assert.Single(children);
        control.OnRead = () =>
        {
            control.OnRead = null;
            control.Mode = GpuMode.Eco;
            File.WriteAllText(models.Model!, "0");
        };
        var next = shutdown.Engine.RecognizeAsync(image, models, default, message =>
        {
            if (loseAgain && message.StartsWith("正在加载") && control.Writes == 1)
            {
                // This time loss precedes Load. Its native device error must end the request.
                control.Mode = GpuMode.Eco;
                File.WriteAllText(models.Model!, "0");
            }
        });
        if (loseAgain) await Assert.ThrowsAsync<UserFeedbackException>(() => next);
        else Assert.Equal(expected, await next);
        Assert.True(File.Exists(models.Model! + ".stale"));
        Assert.True(original.HasExited);
        Assert.Equal(1, control.Writes);
        Assert.Equal(3, children.Count);
        Assert.Equal(loseAgain, children[^1].HasExited);
    }

    [OcrWorkerFact]
    public async Task GpuRecoveryReapsFailedProbesAndReusesSuccessfulWorker()
    {
        var models = Models("unavailable");
        var control = new GpuFixture();
        var manager = new OcrGpuManager(control, () => OcrGpuPolicy.Automatic,
            _ => throw new InvalidOperationException(), _ => Task.CompletedTask, retryDelay: TimeSpan.Zero);
        var probeCount = 0;
        await using var shutdown = new EngineScope(new XiaomiOcr(() =>
        {
            if (++probeCount == 3) File.WriteAllText(models.Model!, "1");
            return StartWorker();
        }, manager));
        using var image = Pixel(0);
        Assert.Equal("SeleVox OCR 123", (await shutdown.Engine.RecognizeAsync(image, models, default)).Text);
        Assert.Equal(1, control.Writes);
        Assert.Equal(3, children.Count);
        Assert.False(children[^1].HasExited);
        await shutdown.Engine.RecognizeAsync(image, models, default);
        Assert.Equal(3, children.Count);
    }

    [OcrWorkerFact]
    public async Task QueuedAndReplacementRequestsDoNotDuplicatePrompt()
    {
        var models = Models("unavailable");
        var control = new GpuFixture();
        var confirming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<OcrGpuConsent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompts = 0;
        var manager = new OcrGpuManager(control, () => OcrGpuPolicy.Ask, async token =>
        {
            prompts++;
            confirming.TrySetResult();
            return await answer.Task.WaitAsync(token);
        }, _ => Task.CompletedTask);
        using var cancellation = new CancellationTokenSource();
        await using var shutdown = new EngineScope(new XiaomiOcr(StartWorker, manager));
        using var image = Pixel(0);
        var first = shutdown.Engine.TestAsync(models, cancellation.Token);
        await confirming.Task.WaitAsync(TimeSpan.FromSeconds(8));
        var queued = shutdown.Engine.RecognizeAsync(image, models, default);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAsync<UserFeedbackException>(() => queued);
        Assert.Equal(1, prompts);
        Assert.Equal(0, control.Writes);
        Assert.All(children, child => Assert.True(child.HasExited));
    }

    [OcrWorkerTheory]
    [InlineData("probe-abort", "连接中断")]
    [InlineData("probe-hang", "超时")]
    public async Task UnhealthyProbeIsRetiredBeforeNextRequest(string fault, string expected)
    {
        using var image = Pixel(0);
        Assert.Contains(expected, (await Assert.ThrowsAsync<UserFeedbackException>(
            () => engine.RecognizeAsync(image, Models(fault), default))).Message);
        Assert.True(Assert.Single(children).HasExited);
        await engine.RecognizeAsync(image, Models("saved"), default);
        Assert.Equal(2, children.Count);
    }

    private sealed class GpuFixture : IOcrGpuControl
    {
        internal int Writes { get; private set; }
        internal GpuMode Mode { get; set; } = GpuMode.Eco;
        internal Action? OnRead { get; set; }
        internal Action? OnWrite { get; set; }
        public GpuMode ReadMode(CancellationToken token)
        {
            var observed = Mode;
            OnRead?.Invoke();
            return observed;
        }
        public GpuSwitchResult EnableStandard(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Writes++;
            OnWrite?.Invoke();
            Mode = GpuMode.Standard;
            return GpuSwitchResult.Requested;
        }
    }

    private sealed record EngineScope(XiaomiOcr Engine) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await Engine.ShutdownAsync();
    }

    [OcrWorkerFact]
    public async Task UnavailableLoadAndDeviceLossReplaceWorkerOnlyForNextRequest()
    {
        using var image = Pixel(0);
        var usable = Models("语言 模型 unavailable");
        Assert.Contains("CUDA 不可用", (await Assert.ThrowsAsync<UserFeedbackException>(
            () => engine.TestAsync(usable, default))).Message);
        Assert.True(Assert.Single(children).HasExited);
        File.WriteAllText(usable.Model!, "1");
        await engine.RecognizeAsync(image, usable, default);
        await engine.TestAsync(usable, default);
        Assert.Equal(2, children.Count);
        Assert.False(children[^1].HasExited);

        using var lost = Pixel(4);
        Assert.Contains("CUDA 不可用", (await Assert.ThrowsAsync<UserFeedbackException>(
            () => engine.RecognizeAsync(lost, usable, default))).Message);
        Assert.Equal(2, children.Count);
        Assert.True(children[^1].HasExited);
        Assert.Equal("SeleVox OCR 123", (await engine.RecognizeAsync(image, usable, default)).Text);
        Assert.Equal(3, children.Count);
        await engine.RetireAsync(null);
        Assert.True(children[^1].HasExited);
    }

    [OcrWorkerFact]
    public async Task FailedCandidateDoesNotReplaceSavedSettings()
    {
        var saved = Models("saved");
        var settings = new Settings { OcrEngine = OcrEngine.XiaomiCuda, XiaomiModelPath = saved.Model,
            XiaomiProjectorPath = saved.Projector };
        using var image = Pixel(0);
        var route = new ScreenOcr(new LocalOcr(), engine);
        var previous = await route.RecognizeAsync(image, settings, default);
        await Assert.ThrowsAsync<UserFeedbackException>(() => engine.TestAsync(Models("invalid"), default));
        Assert.Equal(saved, OcrModels.From(settings));
        Assert.All(children, child => Assert.True(child.HasExited));
        Assert.Equal(previous, await route.RecognizeAsync(image, settings, default));
        Assert.Equal(3, children.Count);
    }

    [OcrWorkerTheory]
    [InlineData(1, "异常退出")]
    [InlineData(2, "超时")]
    [InlineData(6, "无效的通信协议")]
    [InlineData(7, "连接中断")]
    [InlineData(8, "连接中断")]
    [InlineData(9, "无效的通信协议")]
    [InlineData(10, "无效的通信协议")]
    [InlineData(11, "连接中断")]
    public async Task InferenceFaultsAreContained(int signal, string expected)
    {
        var models = Models("saved");
        using var good = Pixel(0);
        using var fault = Pixel(signal);
        await engine.RecognizeAsync(good, models, default);
        var failure = await Assert.ThrowsAsync<UserFeedbackException>(
            () => engine.RecognizeAsync(fault, models, default));
        Assert.Contains(expected, failure.Message);
        Assert.DoesNotContain("版本不匹配", failure.Message);
        Assert.True(Assert.Single(children).HasExited);
        await engine.RecognizeAsync(good, models, default);
        Assert.Equal(2, children.Count);
    }

    [OcrWorkerFact]
    public async Task SuccessfulModelTestWaitsForCleanExit()
    {
        await engine.TestAsync(Models("usable"), default);
        Assert.True(Assert.Single(children).HasExited);
    }

    [OcrWorkerTheory]
    [InlineData("destroy-fail", "释放测试模型时异常退出")]
    [InlineData("destroy-abort", "释放测试模型时异常退出")]
    [InlineData("destroy-hang", "释放测试模型超时，已强制关闭")]
    public async Task FailedTestCleanupIsReportedAndNextRequestRecovers(string fault, string expected)
    {
        var failure = await Assert.ThrowsAsync<UserFeedbackException>(
            () => engine.TestAsync(Models(fault), default));
        Assert.Contains(expected, failure.Message);
        Assert.True(Assert.Single(children).HasExited);

        await engine.TestAsync(Models("usable"), default);
        Assert.Equal(2, children.Count);
        Assert.True(children[^1].HasExited);
    }

    [OcrWorkerFact]
    public async Task CleanupFailureDoesNotReplaceRecognitionError()
    {
        var failure = await Assert.ThrowsAsync<UserFeedbackException>(
            () => engine.TestAsync(Models("wrong-text destroy-fail"), default));
        Assert.Contains("未正确识别测试图片", failure.Message);
        Assert.True(Assert.Single(children).HasExited);
    }

    [OcrWorkerFact]
    public async Task CachedModelRecoversAfterIdleWorkerExitsAbnormally()
    {
        using var image = Pixel(0);
        var models = Models("saved");
        await engine.RecognizeAsync(image, models, default);
        var child = Assert.Single(children);
        child.Kill();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("SeleVox OCR 123", (await engine.RecognizeAsync(image, models, default)).Text);
        Assert.Equal(2, children.Count);
    }

    [OcrWorkerFact]
    public async Task CancelDuringTestCleanupSuppressesSuccessAndWorkerError()
    {
        using var cancel = new CancellationTokenSource();
        var pending = engine.TestAsync(Models("destroy-hang"), cancel.Token);
        var child = await firstChild.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await WaitForEntryAsync(child.Id, "destroy");
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(child.HasExited);
    }

    [OcrWorkerFact]
    public async Task MissingAbiDllIsReportedAsRuntimeError()
    {
        var isolatedPath = Path.Combine(scratch, OcrWorker.FileName);
        File.Copy(WorkerPath, isolatedPath);
        var worker = new OcrWorker(isolatedPath, TimeSpan.FromSeconds(5));
        try
        {
            var failure = await Assert.ThrowsAsync<UserFeedbackException>(() => worker.OpenAsync(default));
            Assert.Contains("运行时缺失", failure.Message);
        }
        finally { Assert.NotEqual(OcrWorkerExit.Pending, await worker.StopAsync(graceful: false)); }
    }

    [OcrWorkerFact]
    public async Task AbortDuringLoadDoesNotPoisonNextRequest()
    {
        Assert.Contains("异常退出", (await Assert.ThrowsAsync<UserFeedbackException>(
            () => engine.TestAsync(Models("load-abort"), default))).Message);
        Assert.True(Assert.Single(children).HasExited);
        await engine.TestAsync(Models("usable"), default);
        Assert.Equal(2, children.Count);
    }

    [OcrWorkerTheory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task CancellationSuppressesEvenSuccessfulReplyAndKeepsSafeModel(int signal)
    {
        using var good = Pixel(0);
        using var wait = Pixel(signal);
        using var cts = new CancellationTokenSource();
        var models = Models("saved");
        await engine.RecognizeAsync(good, models, default);
        var child = Assert.Single(children);
        var pending = engine.RecognizeAsync(wait, models, cts.Token);
        await WaitForEntryAsync(child.Id, "infer");
        cts.Cancel();
        var next = engine.RecognizeAsync(good, models, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal("SeleVox OCR 123", (await next).Text);
        Assert.False(Assert.Single(children).HasExited);
    }

    [OcrWorkerFact]
    public async Task ShutdownKillsWorkerStuckInNativeLoad()
    {
        var pending = engine.TestAsync(Models("load-hang"), default);
        var child = await firstChild.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await WaitForEntryAsync(child.Id, "load");
        await engine.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(child.HasExited);
    }

    [OcrWorkerFact]
    public async Task LargeRgbFrameExceedsAgentMessageLimit()
    {
        using var image = new Bitmap(1920, 1080);
        Assert.Equal("SeleVox OCR 123", (await engine.RecognizeAsync(image, Models("saved"), default)).Text);
    }

    [OcrWorkerTheory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 0, 20)]
    [InlineData(1, 0, 10)]
    [InlineData(2, int.MaxValue, 20)]
    public async Task WorkerRejectsInvalidOrTruncatedFrames(int version, int length, int count)
    {
        using var child = StartRawWorker();
        try
        {
            await child.StandardInput.BaseStream.WriteAsync(Header(1, 1, length, version).AsMemory(0, count));
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(count == 0 ? 0 : 2, child.ExitCode);
        }
        finally { if (!child.HasExited) child.Kill(); }
    }

    [OcrWorkerTheory]
    [InlineData(8193, 1, 24579, 15)]
    [InlineData(8192, 8192, 24576, 15)]
    [InlineData(int.MaxValue, int.MaxValue, -3, 15)]
    [InlineData(1, 1, 4, 15)]
    [InlineData(1, 1, 3, 14)]
    public async Task InvalidImageDimensionsAreRejectedBeforeReadingPixels(int width, int height, int stride, int length)
    {
        using var child = StartRawWorker();
        try
        {
            var input = child.StandardInput.BaseStream;
            var output = child.StandardOutput.BaseStream;
            var reply = new byte[24];
            await input.WriteAsync(Header(1, 1, 0));
            await output.ReadExactlyAsync(reply).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, BitConverter.ToInt32(reply.AsSpan(20)));
            var paths = Encoding.UTF8.GetBytes("model.gguf\0projector.gguf");
            await input.WriteAsync(Header(2, 2, paths.Length));
            await input.WriteAsync(paths);
            await output.ReadExactlyAsync(reply).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, BitConverter.ToInt32(reply.AsSpan(20)));

            using var frame = new MemoryStream();
            using var writer = new BinaryWriter(frame);
            writer.Write(Header(3, 3, length));
            writer.Write(width);
            writer.Write(height);
            writer.Write(stride);
            await input.WriteAsync(frame.ToArray());
            // Keep stdin open so failure proves the header was rejected, rather than a short read.
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, child.ExitCode);
        }
        finally { if (!child.HasExited) child.Kill(); }
    }

    private static Process StartRawWorker() => Process.Start(new ProcessStartInfo(WorkerPath)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
        RedirectStandardOutput = true, RedirectStandardError = true
    })!;

    private static byte[] Header(int op, int id, int length, int version = 2)
    {
        using var frame = new MemoryStream();
        using var writer = new BinaryWriter(frame);
        writer.Write(0x584f5653);
        writer.Write(version);
        writer.Write(op);
        writer.Write(id);
        writer.Write(length);
        return frame.ToArray();
    }

    private static async Task WaitForEntryAsync(int pid, string name)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (true)
        {
            if (EventWaitHandle.TryOpenExisting($@"Local\SeleVox.OcrFixture.{pid}.{name}", out var entered))
            {
                using (entered) Assert.True(entered!.WaitOne(0));
                return;
            }
            await Task.Delay(10, timeout.Token);
        }
    }

    private OcrModels Models(string name)
    {
        var model = Path.Combine(scratch, name + ".gguf");
        var projector = Path.Combine(scratch, "视觉 投影.gguf");
        File.WriteAllBytes(model, []);
        File.WriteAllBytes(projector, []);
        return new(model, projector);
    }

    private static Bitmap Pixel(int red)
    {
        var image = new Bitmap(1, 1);
        image.SetPixel(0, 0, Color.FromArgb(red, 0, 0));
        return image;
    }

    public async ValueTask DisposeAsync()
    {
        try { await engine.ShutdownAsync(); }
        finally
        {
            foreach (var child in children) child.Dispose();
            Directory.Delete(scratch, recursive: true);
        }
    }
}
