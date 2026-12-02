using System.Text.Json;
using SeleVox.App;
using SeleVox.Core;

namespace SeleVox.Tests;

[Trait("Category", "Offline")]
public sealed class OcrGpuTests
{
    [Fact]
    public void OldSettingsDefaultToAskAndPolicyRoundTrips()
    {
        var old = JsonSerializer.Deserialize<Settings>("{}");
        Assert.Equal(OcrGpuPolicy.Ask, old!.OcrGpuPolicy);
        var settings = old with { OcrGpuPolicy = OcrGpuPolicy.Automatic };
        Assert.Equal(settings, JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings)));
        Assert.False((old with { OcrGpuPolicy = (OcrGpuPolicy)99 }).IsValid);
    }

    [Theory]
    [InlineData(OcrGpuPolicy.Automatic, 0, 0, 1, 0)]
    [InlineData(OcrGpuPolicy.Ask, 1, 1, 1, 0)]
    [InlineData(OcrGpuPolicy.Ask, 2, 1, 1, 1)]
    [InlineData(OcrGpuPolicy.Ask, 0, 1, 0, 0)]
    [InlineData(OcrGpuPolicy.Never, 1, 0, 0, 0)]
    public async Task PolicyControlsConsentAndWrites(OcrGpuPolicy policy, int response,
        int prompts, int writes, int remembers)
    {
        var control = new FakeGpu();
        var consent = (OcrGpuConsent)response;
        var confirmed = 0;
        var remembered = 0;
        var manager = new OcrGpuManager(control, () => policy, _ =>
        {
            confirmed++;
            return Task.FromResult(consent);
        }, _ => { remembered++; return Task.CompletedTask; });

        var run = manager.RecoverAsync(14, manager.Authorization, _ => Task.FromResult(0), null, default);
        if (policy == OcrGpuPolicy.Ask && consent == OcrGpuConsent.Cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else Assert.Equal(writes == 0 ? 14 : 0, await run);
        Assert.Equal((prompts, writes, remembers), (confirmed, control.Writes, remembered));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(13)]
    public async Task OtherFailuresNeverConsultHardware(int status)
    {
        var control = new FakeGpu();
        var manager = Automatic(control);
        Assert.Equal(status, await manager.RecoverAsync(status, manager.Authorization, _ => throw new InvalidOperationException(), null, default));
        Assert.Equal(0, control.Reads);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task OnlyConfirmedEcoAllowsHardwareWrites(int mode)
    {
        var control = new FakeGpu { Mode = (GpuMode)mode };
        var manager = Automatic(control);
        var run = manager.RecoverAsync(14, manager.Authorization, _ => throw new InvalidOperationException(), null, default);
        if (control.Mode == GpuMode.AccessDenied)
            Assert.Contains("当前用户", (await Assert.ThrowsAsync<UserFeedbackException>(() => run)).Message);
        else Assert.Equal(14, await run);
        Assert.Equal(0, control.Writes);
    }

    [Theory]
    [InlineData("ROG Strix", 0x00090020u, 0x00090016u)]
    [InlineData("Vivobook", 0x00090120u, 0x00090026u)]
    [InlineData("ProArt", 0x00090120u, 0x00090026u)]
    public void AcpiWritesOnlySelectedEcoEndpoint(string model, uint eco, uint mux)
    {
        var calls = new List<(bool, uint)>();
        var result = AsusOcrGpuControl.Query(model, true, (write, endpoint) =>
        {
            calls.Add((write, endpoint));
            return (write ? 1 : 0x10001, 0);
        }, default);
        Assert.Equal(GpuSwitchResult.Requested, result.Result);
        Assert.Equal([(false, eco), (false, mux), (true, eco)], calls);
    }

    [Theory]
    [InlineData(null, 0x10001, 0, 1)]
    [InlineData(0x10001, null, 0, 1)]
    [InlineData(0x10001, 0x10010, 0, 1)]
    [InlineData(0x1000a, 0x10001, 0, 1)]
    [InlineData(0, 0x10001, 0, 0)]
    [InlineData(0x10001, 0x10000, 0, 5)]
    [InlineData(null, 0x10001, 5, 2)]
    public void AcpiReadFailureAndUnexpectedStatusNeverWrite(int? eco, int? mux, int error, int mode)
    {
        var result = AsusOcrGpuControl.Query("ROG", true, (write, endpoint) =>
        {
            Assert.False(write);
            return endpoint == 0x00090020 ? (eco, error) : (mux, 0);
        }, default);
        Assert.Equal((GpuMode)mode, result.Mode);
    }

    [Theory]
    [InlineData(null, 0, 4)]
    [InlineData(0, 0, 4)]
    [InlineData(2, 0, 4)]
    [InlineData(null, 5, 3)]
    public void AcpiWriteMustReturnAcknowledgement(int? response, int error, int expected)
    {
        var result = AsusOcrGpuControl.Query("ROG", true, (write, endpoint) => write
            ? (response, error) : (endpoint == 0x00090020 ? 0x10001 : -2, 0), default);
        Assert.Equal((GpuSwitchResult)expected, result.Result);
    }

    [Fact]
    public async Task RechecksAfterConfirmationAndWaitsForCuda()
    {
        var control = new FakeGpu();
        var manager = new OcrGpuManager(control, () => OcrGpuPolicy.Ask, _ =>
        {
            control.Mode = GpuMode.Standard;
            return Task.FromResult(OcrGpuConsent.Continue);
        }, _ => Task.CompletedTask, retryDelay: TimeSpan.Zero);
        var results = new Queue<int>([14, 13, 0]);
        Assert.Equal(0, await manager.RecoverAsync(14, manager.Authorization, _ => Task.FromResult(results.Dequeue()), null, default));
        Assert.Empty(results);
        Assert.Equal(0, control.Writes);
    }

    [Fact]
    public async Task CancellationDuringConfirmationPreventsWrite()
    {
        using var cancel = new CancellationTokenSource();
        var control = new FakeGpu();
        var manager = new OcrGpuManager(control, () => OcrGpuPolicy.Ask, _ =>
        {
            cancel.Cancel();
            return Task.FromResult(OcrGpuConsent.Remember);
        }, _ => throw new InvalidOperationException());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.RecoverAsync(14, manager.Authorization, _ => throw new InvalidOperationException(), null, cancel.Token));
        Assert.Equal(0, control.Writes);
    }

    [Fact]
    public async Task TimeoutCancelsBlockedProbeAndNeverWritesTwice()
    {
        var control = new FakeGpu();
        var manager = Automatic(control, TimeSpan.FromMilliseconds(250));
        var error = await Assert.ThrowsAsync<UserFeedbackException>(() =>
            manager.RecoverAsync(14, manager.Authorization, async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return 0;
            }, null, default));
        Assert.Contains("超时", error.Message);
        Assert.Equal(1, control.Writes);
    }

    [Fact]
    public async Task CancellationLeavesAnInFlightFirmwareCallExclusive()
    {
        using var cancel = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new FakeGpu
        {
            OnWrite = () =>
            {
                entered.SetResult();
                release.Wait(TimeSpan.FromSeconds(5));
                finished.SetResult();
            }
        };
        var manager = Automatic(control);
        var first = manager.RecoverAsync(14, manager.Authorization, _ => Task.FromResult(0), null, cancel.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            await Assert.ThrowsAsync<UserFeedbackException>(() =>
                manager.RecoverAsync(14, manager.Authorization, _ => Task.FromResult(0), null, default));
            Assert.Equal(1, control.Writes);
        }
        finally
        {
            release.Set();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task HungSettingsReadBoundsAllWaitersAndCannotAuthorizeLater()
    {
        using var block = new BlockedCall();
        var control = new FakeGpu { OnRead = read => { if (read == 1) block.Wait(); } };
        var manager = Automatic(control, access: TimeSpan.FromMilliseconds(150));
        var settings = manager.ReadModeAsync(default);
        try
        {
            await block.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // OCR and later settings flushes share one slot with the original read.
            using var cancel = new CancellationTokenSource();
            var canceled = manager.ReadModeAsync(cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
            var ocr = manager.RecoverAsync(14, manager.Authorization, _ => Task.FromResult(0), null, default);
            Assert.Equal(GpuMode.TimedOut, await settings);
            await Assert.ThrowsAsync<UserFeedbackException>(() => ocr);
            var repeat = Enumerable.Range(0, 5).Select(_ => manager.ReadModeAsync(default)).ToArray();
            Assert.All(await Task.WhenAll(repeat), mode => Assert.Equal(GpuMode.TimedOut, mode));
            Assert.Equal((1, 0), (control.Reads, control.Writes));
        }
        finally { block.Release(); }
        Assert.Equal(0, await manager.RecoverAsync(14, manager.Authorization, _ => Task.FromResult(0), null, default));
        Assert.Equal((3, 1), (control.Reads, control.Writes));
    }

    [Fact]
    public async Task HungFirmwareRecheckExpiresBeforeDevsAndKeepsSlot()
    {
        using var block = new BlockedCall();
        var control = new FakeGpu { BeforeWrite = block.Wait };
        var manager = Automatic(control, TimeSpan.FromMilliseconds(350), TimeSpan.FromMilliseconds(120));
        var recovery = manager.RecoverAsync(14, manager.Authorization, _ => Task.FromResult(0), null, default);
        try
        {
            await block.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<UserFeedbackException>(() => recovery);
            Assert.Equal(GpuMode.TimedOut, await manager.ReadModeAsync(default));
            Assert.Equal((1, 0), (control.Reads, control.Writes));
        }
        finally { block.Release(); }
        Assert.Equal(GpuMode.Eco, await manager.ReadModeAsync(default));
        Assert.Equal((2, 0), (control.Reads, control.Writes));
    }

    [Fact]
    public async Task HungRecoveryPollNeverStartsProbeOrCompetingAccess()
    {
        using var block = new BlockedCall();
        var control = new FakeGpu { OnRead = read => { if (read == 2) block.Wait(); } };
        var manager = Automatic(control, access: TimeSpan.FromMilliseconds(150));
        var probes = 0;
        var recovery = manager.RecoverAsync(14, manager.Authorization, _ => { probes++; return Task.FromResult(0); }, null, default);
        try
        {
            await block.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<UserFeedbackException>(() => recovery);
            Assert.Equal(GpuMode.TimedOut, await manager.ReadModeAsync(default));
            Assert.Equal((2, 1, 0), (control.Reads, control.Writes, probes));
        }
        finally { block.Release(); }
        Assert.Equal(GpuMode.Standard, await manager.ReadModeAsync(default));
    }

    [Fact]
    public async Task ShutdownReleasesReadWaitersBeforeFirmwareReturns()
    {
        using var block = new BlockedCall();
        var control = new FakeGpu { OnRead = _ => block.Wait() };
        var manager = Automatic(control, access: TimeSpan.FromSeconds(10));
        var active = manager.ReadModeAsync(default);
        try
        {
            await block.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var queued = manager.ReadModeAsync(default);
            manager.Shutdown();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(TimeSpan.FromSeconds(2)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(2)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.ReadModeAsync(default));
            Assert.Equal((1, 0), (control.Reads, control.Writes));
        }
        finally { block.Release(); }
    }

    [Fact]
    public void CancelledAcpiReadDoesNotSendSubsequentIoctls()
    {
        using var cancel = new CancellationTokenSource();
        var calls = new List<(bool, uint)>();
        Assert.Throws<OperationCanceledException>(() => AsusOcrGpuControl.Query("ROG", true, (write, address) =>
        {
            calls.Add((write, address));
            cancel.Cancel();
            return (0x10001, 0);
        }, cancel.Token));
        Assert.Equal([(false, 0x00090020u)], calls);
    }

    private sealed class BlockedCall : IDisposable
    {
        private readonly ManualResetEventSlim release = new();
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim finished = new();

        internal void Wait()
        {
            Entered.TrySetResult();
            try { release.Wait(TimeSpan.FromSeconds(6)); }
            finally { finished.Set(); }
        }

        internal void Release() => release.Set();

        public void Dispose()
        {
            release.Set();
            if (Entered.Task.IsCompleted && !finished.Wait(TimeSpan.FromSeconds(3))) return;
            release.Dispose();
            finished.Dispose();
        }
    }

    private static OcrGpuManager Automatic(FakeGpu control, TimeSpan? timeout = null, TimeSpan? access = null) =>
        new(control, () => OcrGpuPolicy.Automatic, _ => throw new InvalidOperationException(), _ => Task.CompletedTask, timeout, accessTimeout: access);

    private sealed class FakeGpu : IOcrGpuControl
    {
        internal GpuMode Mode { get; set; } = GpuMode.Eco;
        internal int Writes { get; private set; }
        internal int Reads { get; private set; }
        internal Action? OnWrite { get; init; }
        internal Action? BeforeWrite { get; init; }
        internal Action<int>? OnRead { get; init; }
        public GpuMode ReadMode(CancellationToken token)
        {
            Reads++;
            OnRead?.Invoke(Reads);
            return Mode;
        }
        public GpuSwitchResult EnableStandard(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            BeforeWrite?.Invoke();
            token.ThrowIfCancellationRequested();
            if (Mode != GpuMode.Eco) return GpuSwitchResult.AlreadyEnabled;
            Writes++;
            OnWrite?.Invoke();
            Mode = GpuMode.Standard;
            return GpuSwitchResult.Requested;
        }
    }
}
