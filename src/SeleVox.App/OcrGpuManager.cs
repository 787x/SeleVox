using System.Diagnostics;
using SeleVox.Core;

namespace SeleVox.App;

internal enum OcrGpuConsent { Cancel, Continue, Remember }

internal sealed class OcrGpuManager(IOcrGpuControl control, Func<OcrGpuPolicy> policy,
    Func<CancellationToken, Task<OcrGpuConsent>> confirm, Func<CancellationToken, Task> remember,
    TimeSpan? recoveryTimeout = null, TimeSpan? retryDelay = null, TimeSpan? accessTimeout = null)
{
    private readonly SemaphoreSlim hardware = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private int authorization;
    internal int Authorization
    {
        get
        {
            var current = Volatile.Read(ref authorization);
            return (current & 1) == 0 ? current : -1;
        }
    }

    // Reserve two seconds of the overall budget for the final forced Worker reap.
    private TimeSpan RecoveryBudget => recoveryTimeout ?? TimeSpan.FromSeconds(28);

    internal void Shutdown() => shutdown.Cancel();

    internal Task<GpuMode> ReadModeAsync(CancellationToken token) =>
        AccessAsync(control.ReadMode, accessTimeout ?? TimeSpan.FromSeconds(1), GpuMode.TimedOut, token);

    private async Task<T> AccessAsync<T>(Func<CancellationToken, T> operation, TimeSpan timeout, T timedOut,
        CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown.Token);
        limit.CancelAfter(timeout);
        var accessToken = limit.Token;
        try
        {
            await hardware.WaitAsync(accessToken).ConfigureAwait(false);
            // The background call owns the slot until the actual device access returns.
            // Waiters time out without scheduling another synchronous driver call.
            var pending = Task.Run(() =>
            {
                try
                {
                    accessToken.ThrowIfCancellationRequested();
                    return operation(accessToken);
                }
                finally { hardware.Release(); }
            });
            _ = pending.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var result = await pending.WaitAsync(accessToken).ConfigureAwait(false);
            accessToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !shutdown.IsCancellationRequested &&
            accessToken.IsCancellationRequested)
        {
            return timedOut;
        }
    }

    internal async Task<int> ProbeAndRecoverAsync(int requestAuthorization, Func<CancellationToken, Task<int>> probe,
        Action<string>? progress, CancellationToken token, long started)
    {
        using var deadline = CreateDeadline(RecoveryBudget - Stopwatch.GetElapsedTime(started), token);
        int status;
        try
        {
            status = await probe(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw RecoveryTimedOut();
        }
        return await RecoverAsync(status, requestAuthorization, probe, progress, token,
            Stopwatch.GetElapsedTime(started)).ConfigureAwait(false);
    }

    // The Xiaomi engine serializes authorization and Worker ownership.
    internal async Task<int> RecoverAsync(int status, int requestAuthorization, Func<CancellationToken, Task<int>> probe,
        Action<string>? progress, CancellationToken token, TimeSpan elapsed = default)
    {
        if (status != 14 || requestAuthorization != Volatile.Read(ref authorization) || policy() == OcrGpuPolicy.Never) return status;
        var started = Stopwatch.GetTimestamp();
        using var initial = CreateDeadline(RecoveryBudget - elapsed, token);
        GpuMode mode;
        try { mode = await ReadModeAsync(initial.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && initial.IsCancellationRequested)
        {
            throw RecoveryTimedOut();
        }
        CheckModeAccess(mode);
        if (mode != GpuMode.Eco) return status;
        token.ThrowIfCancellationRequested();

        Interlocked.Increment(ref authorization);
        try
        {
            // Only hardware/Worker work consumes the recovery budget.
            var remaining = RecoveryBudget - elapsed - Stopwatch.GetElapsedTime(started);
            if (policy() == OcrGpuPolicy.Ask)
            {
                var consent = await confirm(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (consent == OcrGpuConsent.Cancel) throw new OperationCanceledException(token);
                if (consent == OcrGpuConsent.Remember) await remember(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            return policy() == OcrGpuPolicy.Never ? status :
                await SwitchAsync(status, probe, progress, token, remaining).ConfigureAwait(false);
        }
        finally { Interlocked.Increment(ref authorization); }
    }

    private async Task<int> SwitchAsync(int status, Func<CancellationToken, Task<int>> probe,
        Action<string>? progress, CancellationToken token, TimeSpan remaining)
    {
        using var deadline = CreateDeadline(remaining, token);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            progress?.Invoke("正在切换至标准（Standard）显卡模式…");
            switch (await AccessAsync(control.EnableStandard, TimeSpan.FromSeconds(20),
                GpuSwitchResult.TimedOut, deadline.Token).ConfigureAwait(false))
            {
                case GpuSwitchResult.TimedOut: throw AccessTimedOut();
                case GpuSwitchResult.AccessDenied: throw PermissionError();
                case GpuSwitchResult.Failed:
                    throw new UserFeedbackException("ASUS 固件未确认显卡切换。请检查当前显卡模式，必要时手动切换后重试。");
                case GpuSwitchResult.Unavailable:
                    throw new UserFeedbackException("无法确认当前 ASUS 显卡模式。请手动切换至标准模式后重试。");
            }

            progress?.Invoke("正在等待 NVIDIA CUDA 就绪…");
            while (true)
            {
                var mode = await ReadModeAsync(deadline.Token).ConfigureAwait(false);
                CheckModeAccess(mode);
                if (mode is GpuMode.Standard or GpuMode.Ultimate)
                {
                    status = await probe(deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    if (status is not (6 or 13 or 14)) return status;
                }
                await Task.Delay(retryDelay ?? TimeSpan.FromMilliseconds(500), deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw RecoveryTimedOut();
        }
    }

    private static CancellationTokenSource CreateDeadline(TimeSpan remaining, CancellationToken token)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (remaining <= TimeSpan.Zero) limit.Cancel();
        else limit.CancelAfter(remaining);
        return limit;
    }

    private static void CheckModeAccess(GpuMode mode)
    {
        if (mode == GpuMode.AccessDenied) throw PermissionError();
        if (mode == GpuMode.TimedOut) throw AccessTimedOut();
    }

    private static UserFeedbackException AccessTimedOut() =>
        new("ASUS 显卡控制接口响应超时。请检查当前显卡模式，待固件操作结束后重试。");

    private static UserFeedbackException RecoveryTimedOut() =>
        new("等待 NVIDIA CUDA 就绪超时。请检查显卡模式、驱动和外部显卡管理软件后重试。");

    private static UserFeedbackException PermissionError() =>
        new("当前用户无法访问 ASUS 显卡模式控制接口。请手动切换至标准模式后重试。");
}
