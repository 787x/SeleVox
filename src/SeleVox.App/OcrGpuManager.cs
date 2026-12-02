using SeleVox.Core;

namespace SeleVox.App;

internal enum OcrGpuConsent { Cancel, Continue, Remember }

internal sealed class OcrGpuManager(IOcrGpuControl control, Func<OcrGpuPolicy> policy,
    Func<CancellationToken, Task<OcrGpuConsent>> confirm, Func<CancellationToken, Task> remember,
    TimeSpan? recoveryTimeout = null, TimeSpan? retryDelay = null)
{
    private int authorization;
    private Task<GpuSwitchResult>? pendingSwitch;
    internal int Authorization
    {
        get
        {
            var current = Volatile.Read(ref authorization);
            return (current & 1) == 0 ? current : -1;
        }
    }

    // The Xiaomi engine serializes authorization, hardware writes and worker ownership.
    internal async Task<int> RecoverAsync(int status, int requestAuthorization, Func<CancellationToken, Task<int>> probe,
        Action<string>? progress, CancellationToken token)
    {
        if (status != 14 || requestAuthorization != Volatile.Read(ref authorization) || policy() == OcrGpuPolicy.Never) return status;
        var mode = await Task.Run(control.ReadMode, token).WaitAsync(token).ConfigureAwait(false);
        if (mode == GpuMode.AccessDenied) throw PermissionError();
        if (mode != GpuMode.Eco) return status;
        token.ThrowIfCancellationRequested();

        Interlocked.Increment(ref authorization);
        try
        {
            return await SwitchAsync(status, probe, progress, token).ConfigureAwait(false);
        }
        finally { Interlocked.Increment(ref authorization); }
    }

    private async Task<int> SwitchAsync(int status, Func<CancellationToken, Task<int>> probe,
        Action<string>? progress, CancellationToken token)
    {
        if (policy() == OcrGpuPolicy.Ask)
        {
            var consent = await confirm(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (consent == OcrGpuConsent.Cancel) throw new OperationCanceledException(token);
            if (consent == OcrGpuConsent.Remember) await remember(token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (policy() == OcrGpuPolicy.Never) return status;
        if (pendingSwitch is { IsCompleted: false })
            throw new UserFeedbackException("上一次 ASUS 固件指令尚未返回。请检查显卡模式后重试。");

        // Reserve two seconds for the final forced Worker reap.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(recoveryTimeout ?? TimeSpan.FromSeconds(28));
        try
        {
            progress?.Invoke("正在切换至标准（Standard）显卡模式…");
            var switchToken = deadline.Token;
            pendingSwitch = Task.Run(() => control.EnableStandard(switchToken), switchToken);
            _ = pendingSwitch.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            switch (await pendingSwitch.WaitAsync(switchToken).ConfigureAwait(false))
            {
                case GpuSwitchResult.AccessDenied: throw PermissionError();
                case GpuSwitchResult.Failed:
                    throw new UserFeedbackException("ASUS 固件未确认显卡切换。请检查当前显卡模式，必要时手动切换后重试。");
                case GpuSwitchResult.Unavailable:
                    throw new UserFeedbackException("无法确认当前 ASUS 显卡模式。请手动切换至标准模式后重试。");
            }

            progress?.Invoke("正在等待 NVIDIA CUDA 就绪…");
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var mode = await Task.Run(control.ReadMode, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
                if (mode == GpuMode.AccessDenied) throw PermissionError();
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
            throw new UserFeedbackException("等待 NVIDIA CUDA 就绪超时。请检查显卡模式、驱动和外部显卡管理软件后重试。");
        }
    }

    private static UserFeedbackException PermissionError() =>
        new("当前用户无法访问 ASUS 显卡模式控制接口。请手动切换至标准模式后重试。");
}
