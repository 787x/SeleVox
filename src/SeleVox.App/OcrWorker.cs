using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SeleVox.Core;

namespace SeleVox.App;

internal enum OcrWorkerExit { Clean, Abnormal, Forced, Pending }

internal sealed class OcrWorker
{
    internal const string FileName = "selevox_ocr_worker.exe";
    private const uint Magic = 0x584f5653, Version = 2, Response = 0x80000000;
    private const uint Hello = 1, Load = 2, Recognize = 3, Cancel = 4, Probe = 5;
    private const int HeaderSize = 20, MaxText = 1024 * 1024;
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;
    private const string RuntimeError = "Xiaomi OCR 运行时缺失、损坏或版本不匹配，请修复 OcrCuda 文件。";
    private const string ProtocolError = "Xiaomi OCR Worker 返回了无效的通信协议数据，请检查 OcrCuda 文件后重试。";
    private const string ConnectionError = "Xiaomi OCR Worker 异常退出或连接中断，请重试。若反复发生，请检查 NVIDIA GPU 和驱动。";
    private const string TimeoutError = "Xiaomi OCR Worker 超时，已停止本次操作。请检查 NVIDIA GPU 和驱动后重试。";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Process process;
    private readonly SafeFileHandle job;
    private readonly Stream input, output, errorOutput;
    private readonly TimeSpan? requestTimeout;
    private uint id;

    internal OcrWorker(string path, TimeSpan? requestTimeout = null)
    {
        this.requestTimeout = requestTimeout;
        job = CreateJobObjectW(0, 0);
        if (job.IsInvalid || !SetInformationJobObject(job, ExtendedLimitInformation,
            new JobLimits { Flags = KillOnJobClose }, (uint)Marshal.SizeOf<JobLimits>()))
        {
            job.Dispose();
            throw new UserFeedbackException("无法创建 Xiaomi OCR Worker 的进程隔离环境。");
        }

        process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = path, WorkingDirectory = Path.GetDirectoryName(path)!,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = Utf8
            }
        };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            process.Dispose();
            job.Dispose();
            throw new UserFeedbackException(RuntimeError);
        }

        // The worker waits for Hello before loading the DLL. Closing stdin also
        // ends startup if the parent dies before job assignment.
        if (!AssignProcessToJobObject(job, process.SafeHandle))
        {
            try
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(750)) process.Kill();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            finally
            {
                process.Dispose();
                job.Dispose();
            }
            throw new UserFeedbackException("无法将 Xiaomi OCR Worker 加入进程隔离环境。");
        }
        input = process.StandardInput.BaseStream;
        output = process.StandardOutput.BaseStream;
        errorOutput = process.StandardError.BaseStream;
        ObserveFault(errorOutput.CopyToAsync(Stream.Null));
    }

    internal bool StopPending => job.IsClosed;
    internal bool IsAlive => !process.HasExited;
    internal int ProcessId => process.Id;

    internal async Task OpenAsync(CancellationToken token)
    {
        if ((await RequestAsync(Hello, [], null, TimeSpan.FromSeconds(15), token).ConfigureAwait(false)).Status != 0)
            throw new UserFeedbackException(RuntimeError);
    }

    internal Task<int> LoadAsync(OcrModels models, CancellationToken token) =>
        RequestModelsAsync(Load, models, TimeSpan.FromMinutes(3), token);

    internal Task<int> ProbeAsync(OcrModels models, CancellationToken token) =>
        RequestModelsAsync(Probe, models, TimeSpan.FromSeconds(6), token);

    private async Task<int> RequestModelsAsync(uint op, OcrModels models, TimeSpan timeout, CancellationToken token)
    {
        byte[] paths;
        try { paths = Utf8.GetBytes(models.Model + "\0" + models.Projector); }
        catch (EncoderFallbackException) { throw new UserFeedbackException("Xiaomi OCR 模型路径包含无效字符。"); }
        if (paths.Length > 2 * 32768 * 4)
            throw new UserFeedbackException("Xiaomi OCR 模型路径过长。");
        return (await RequestAsync(op, paths, null, timeout, token).ConfigureAwait(false)).Status;
    }

    internal Task<(int Status, string Text)> RecognizeAsync(OcrRgb24 rgb, CancellationToken token)
    {
        var dimensions = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(dimensions.AsSpan(0), rgb.Width);
        BinaryPrimitives.WriteInt32LittleEndian(dimensions.AsSpan(4), rgb.Height);
        BinaryPrimitives.WriteInt32LittleEndian(dimensions.AsSpan(8), rgb.Stride);
        return RequestAsync(Recognize, dimensions, rgb.Pixels, TimeSpan.FromMinutes(2), token);
    }

    private async Task<(int Status, string Text)> RequestAsync(uint op, byte[] payload, byte[]? pixels,
        TimeSpan timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = checked(++id);
        var write = WriteAsync(op, request, payload, pixels);
        var exchange = ReceiveAsync(write, op, request);
        try
        {
            try
            {
                return await exchange.WaitAsync(requestTimeout ?? timeout, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (write.IsCompletedSuccessfully && op is not (Hello or Probe))
            {
                // The complete image must precede Cancel on the same pipe. If still
                // uploading, the caller retires the worker and breaks the blocked pipe.
                var cancel = CancelAsync(exchange, request);
                try { return await cancel.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                finally { ObserveFault(cancel); }
            }
        }
        catch (TimeoutException)
        {
            throw new UserFeedbackException(TimeoutError);
        }
        catch (InvalidDataException)
        {
            throw new UserFeedbackException(ProtocolError);
        }
        catch (DecoderFallbackException)
        {
            throw new UserFeedbackException(ProtocolError);
        }
        catch (IOException)
        {
            await WaitForExitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            var startupFailure = op == Hello && process.HasExited &&
                unchecked((uint)process.ExitCode) is 0xc0000135 or 0xc000007b or 0xc0000142 or 2;
            throw new UserFeedbackException(startupFailure ? RuntimeError : ConnectionError);
        }
        finally { ObserveFault(exchange); }
    }

    private async Task<(int Status, string Text)> CancelAsync(Task<(int Status, string Text)> exchange, uint request)
    {
        if (!exchange.IsCompleted)
            await WriteAsync(Cancel, request, [], null).ConfigureAwait(false);
        return await exchange.ConfigureAwait(false);
    }

    private async Task WriteAsync(uint op, uint request, byte[] payload, byte[]? pixels)
    {
        var header = new byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0), Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), op);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), request);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), payload.Length + (pixels?.Length ?? 0));
        await input.WriteAsync(header).ConfigureAwait(false);
        if (payload.Length != 0) await input.WriteAsync(payload).ConfigureAwait(false);
        if (pixels is not null) await input.WriteAsync(pixels).ConfigureAwait(false);
        await input.FlushAsync().ConfigureAwait(false);
    }

    private async Task<(int Status, string Text)> ReceiveAsync(Task write, uint op, uint request)
    {
        await write.ConfigureAwait(false);
        var header = new byte[HeaderSize];
        // EOF at any point in a frame means the pipe disconnected. A complete
        // header or body can be checked separately for invalid protocol data.
        await output.ReadExactlyAsync(header).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16));
        if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0)) != Magic ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)) != Version ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8)) != (op | Response) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12)) != request ||
            length < 4 || length > 4 + MaxText || (op != Recognize && length != 4))
            throw new InvalidDataException();
        var body = new byte[length];
        await output.ReadExactlyAsync(body).ConfigureAwait(false);
        var status = BinaryPrimitives.ReadInt32LittleEndian(body);
        if ((op == Hello ? status is not (0 or 100) : status is < 0 or > 14) || (status != 0 && length != 4))
            throw new InvalidDataException();
        return (status, Utf8.GetString(body.AsSpan(4)));
    }

    internal async Task<OcrWorkerExit> StopAsync(bool graceful)
    {
        var exitedBeforeJobClose = !job.IsClosed && process.HasExited;
        try
        {
            if (graceful && !job.IsClosed && !exitedBeforeJobClose)
            {
                CloseInput();
                exitedBeforeJobClose = await WaitForExitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
        }
        finally { job.Dispose(); } // KILL_ON_JOB_CLOSE also applies if the parent process dies.
        if (!exitedBeforeJobClose && !await WaitForExitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
            return OcrWorkerExit.Pending;
        var exit = !exitedBeforeJobClose ? OcrWorkerExit.Forced :
            process.ExitCode == 0 ? OcrWorkerExit.Clean : OcrWorkerExit.Abnormal;
        CloseInput();
        output.Dispose();
        errorOutput.Dispose();
        process.Dispose();
        return exit;
    }

    private void CloseInput()
    {
        try { input.Dispose(); }
        catch (IOException) { /* The peer may already have closed the pipe. */ }
    }

    private async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        if (process.HasExited) return true;
        using var deadline = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on Windows x64.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct JobLimits
    {
        [FieldOffset(16)] internal uint Flags;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, in JobLimits limits, uint length);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
