// SPDX-License-Identifier: GPL-3.0-only
// ASUS ACPI transport and GPU mode conventions adapted from G-Helper (Serge and contributors),
// upstream f4b1435fecdee4b6bf4e9c0efa1d25944a8237b6. See docs/OcrCuda.md.
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace SeleVox.App;

internal enum GpuMode { Unsupported, Unknown, AccessDenied, Eco, Standard, Ultimate, TimedOut }
internal enum GpuSwitchResult { Requested, AlreadyEnabled, Unavailable, AccessDenied, Failed, TimedOut }

internal interface IOcrGpuControl
{
    GpuMode ReadMode(CancellationToken token);
    GpuSwitchResult EnableStandard(CancellationToken token);
}

internal sealed class AsusOcrGpuControl : IOcrGpuControl
{
    private const uint Dsts = 0x53545344, Devs = 0x53564544, ControlCode = 0x0022240c;
    private const int AccessDenied = 5;
    private const string SystemContainer = "{00000000-0000-0000-ffff-ffffffffffff}";
    private const string DisplayClass = "{4d36e968-e325-11ce-bfc1-08002be10318}";

    public GpuMode ReadMode(CancellationToken token) => Access(false, token).Mode;
    public GpuSwitchResult EnableStandard(CancellationToken token) => Access(true, token).Result;

    private static (GpuMode Mode, GpuSwitchResult Result) Access(bool enable, CancellationToken token)
    {
        try
        {
            using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            var vendor = bios?.GetValue("SystemManufacturer") as string;
            var model = bios?.GetValue("SystemProductName") as string ?? "";
            if (vendor?.StartsWith("ASUS", StringComparison.OrdinalIgnoreCase) != true ||
                model.Contains("ROG Ally", StringComparison.OrdinalIgnoreCase) || !HasNvidiaHybridPci())
                return (GpuMode.Unsupported, GpuSwitchResult.Unavailable);

            token.ThrowIfCancellationRequested();
            using var handle = CreateFileW(@"\\.\ATKACPI", 0xc0000000, 3, 0, 3, 0x80, 0);
            if (handle.IsInvalid)
                return Marshal.GetLastPInvokeError() switch
                {
                    AccessDenied => (GpuMode.AccessDenied, GpuSwitchResult.AccessDenied),
                    2 or 3 => (GpuMode.Unsupported, GpuSwitchResult.Unavailable),
                    _ => (GpuMode.Unknown, GpuSwitchResult.Failed)
                };

            return Query(model, enable, (write, endpoint) => Call(handle, write, endpoint, token), token);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            return (GpuMode.AccessDenied, GpuSwitchResult.AccessDenied);
        }
        catch (IOException)
        {
            return (GpuMode.Unknown, GpuSwitchResult.Failed);
        }
    }

    internal static (GpuMode Mode, GpuSwitchResult Result) Query(string model, bool enable,
        Func<bool, uint, (int? Value, int Error)> call, CancellationToken token)
    {
        var vivo = new[] { "Vivobook", "Zenbook", "ProArt", "EXPERTBOOK", " V16", "ASUSLaptop" }
            .Any(name => model.Contains(name, StringComparison.OrdinalIgnoreCase));
        uint ecoEndpoint = vivo ? 0x00090120u : 0x00090020u;
        token.ThrowIfCancellationRequested();
        var (eco, ecoError) = call(false, ecoEndpoint);
        token.ThrowIfCancellationRequested();
        var (mux, muxError) = call(false, vivo ? 0x00090026u : 0x00090016u);
        if (ecoError == AccessDenied || muxError == AccessDenied)
            return (GpuMode.AccessDenied, GpuSwitchResult.AccessDenied);
        if (eco is null || mux is null)
            return (GpuMode.Unknown, GpuSwitchResult.Failed);
        if (mux == 0x10000)
            return (GpuMode.Ultimate, GpuSwitchResult.AlreadyEnabled);
        if (eco is 0 or -2)
            return (GpuMode.Unsupported, GpuSwitchResult.Unavailable);
        if (mux is not (0x10001 or 0 or -2) || eco is not (0x10000 or 0x10001))
            return (GpuMode.Unknown, GpuSwitchResult.Unavailable);
        if (eco == 0x10000) return (GpuMode.Standard, GpuSwitchResult.AlreadyEnabled);
        if (!enable) return (GpuMode.Eco, GpuSwitchResult.Unavailable);
        token.ThrowIfCancellationRequested();
        var (result, error) = call(true, ecoEndpoint);
        return (GpuMode.Eco, error == AccessDenied ? GpuSwitchResult.AccessDenied :
            result == 1 ? GpuSwitchResult.Requested : GpuSwitchResult.Failed);
    }

    private static bool HasNvidiaHybridPci()
    {
        // Windows keeps installed PCI devnodes when Eco removes the GPU from live
        // enumeration. Require an ASUS NVIDIA display subsystem and an Intel/AMD
        // display adapter in the system container, which excludes external GPU containers.
        using var pci = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI");
        if (pci is null) return false;
        var nvidia = false;
        var otherDisplay = false;
        foreach (var name in pci.GetSubKeyNames())
        {
            var isNvidia = name.StartsWith("VEN_10DE&", StringComparison.OrdinalIgnoreCase) &&
                name.Split('&').Any(part => part.StartsWith("SUBSYS_", StringComparison.OrdinalIgnoreCase) &&
                    part.Length == 15 && part.EndsWith("1043", StringComparison.OrdinalIgnoreCase));
            var isIntelOrAmd = name.StartsWith("VEN_8086&", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("VEN_1002&", StringComparison.OrdinalIgnoreCase);
            if (!isNvidia && !isIntelOrAmd) continue;
            using var hardware = pci.OpenSubKey(name);
            if (hardware is null) continue;
            foreach (var instance in hardware.GetSubKeyNames())
            {
                using var device = hardware.OpenSubKey(instance);
                if (!string.Equals(device?.GetValue("ClassGUID") as string, DisplayClass, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(device?.GetValue("ContainerID") as string, SystemContainer, StringComparison.OrdinalIgnoreCase))
                    continue;
                nvidia |= isNvidia;
                otherDisplay |= isIntelOrAmd;
            }
            if (nvidia && otherDisplay) return true;
        }
        return false;
    }

    private static (int? Value, int Error) Call(SafeFileHandle handle, bool write, uint endpoint, CancellationToken token)
    {
        var input = new byte[16];
        var output = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(input, write ? Devs : Dsts);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8), endpoint);
        // Both DSTS and the only permitted DEVS (leave Eco) use zero for the second argument.
        token.ThrowIfCancellationRequested();
        if (!DeviceIoControl(handle, ControlCode, input, (uint)input.Length, output,
            (uint)output.Length, out var length, 0))
            return (null, Marshal.GetLastPInvokeError());
        return length is >= 4 and <= 16 ? (BinaryPrimitives.ReadInt32LittleEndian(output), 0) : (null, 0);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, uint inputLength,
        [Out] byte[] output, uint outputLength, out uint returned, nint overlapped);
}
