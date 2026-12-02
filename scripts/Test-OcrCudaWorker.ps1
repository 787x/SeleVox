#requires -Version 7.2
param([Parameter(Mandatory)][string]$Directory, [switch]$ExpectRuntimeError)
$ErrorActionPreference = 'Stop'
$worker = Join-Path (Resolve-Path -LiteralPath $Directory).Path 'selevox_ocr_worker.exe'
$info = [Diagnostics.ProcessStartInfo]::new($worker)
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardInput = $true
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
$child = [Diagnostics.Process]::Start($info)
try {
    $discard = $child.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
    $frame = [byte[]]::new(20)
    [BitConverter]::GetBytes([uint32]0x584f5653).CopyTo($frame, 0)
    [BitConverter]::GetBytes([uint32]2).CopyTo($frame, 4)
    [BitConverter]::GetBytes([uint32]1).CopyTo($frame, 8)
    [BitConverter]::GetBytes([uint32]1).CopyTo($frame, 12)
    $child.StandardInput.BaseStream.Write($frame, 0, $frame.Length)
    $child.StandardInput.Close()
    $reply = [byte[]]::new(24)
    $read = $child.StandardOutput.BaseStream.ReadExactlyAsync($reply, 0, $reply.Length).AsTask()
    $null = $read.WaitAsync([TimeSpan]::FromSeconds(15)).GetAwaiter().GetResult()
    $status = if ($ExpectRuntimeError) { 100 } else { 0 }
    $exit = if ($ExpectRuntimeError) { 1 } else { 0 }
    if ([BitConverter]::ToUInt32($reply, 0) -ne 0x584f5653 -or [BitConverter]::ToUInt32($reply, 4) -ne 2 -or
        [BitConverter]::ToUInt32($reply, 8) -ne 2147483649 -or [BitConverter]::ToUInt32($reply, 12) -ne 1 -or
        [BitConverter]::ToUInt32($reply, 16) -ne 4 -or [BitConverter]::ToInt32($reply, 20) -ne $status -or
        !$child.WaitForExit(5000) -or $child.ExitCode -ne $exit -or $child.StandardOutput.BaseStream.ReadByte() -ne -1) {
        throw 'OCR Worker handshake or exit status mismatch'
    }
    $null = $discard.GetAwaiter().GetResult()
    Write-Host "OCR Worker protocol 2 handshake returned status $status"
} finally {
    if (!$child.HasExited) { $child.Kill() }
    $child.Dispose()
}
