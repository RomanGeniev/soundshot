using System;
using System.Runtime.InteropServices;

namespace GraphiteCompanion.Services;

// One dispatcher-owned policy per selected display. The lifetime of the retry
// budget is independent of the lifetime of a particular FFmpeg process.
internal sealed class ReplayRecovery
{
    internal enum Fault { Unknown, AccessLost, AccessDenied, DeviceError }

    internal static Fault Classify(string message)
    {
        // ddagrab prints the HRESULT in hex (usually without the 0x prefix).
        // Inspect only the result field, never an address from the log prefix.
        const string acquire = "AcquireNextFrame failed:";
        int index = message.IndexOf(acquire, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            var code = message.AsSpan(index + acquire.Length).TrimStart();
            if (code.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) code = code[2..];
            if (code.Length >= 8 && (code.Length == 8 || !char.IsAsciiHexDigit(code[8])) &&
                uint.TryParse(code[..8], System.Globalization.NumberStyles.AllowHexSpecifier, null, out uint hr))
                return hr switch
                {
                    0x887A0026 => Fault.AccessLost,
                    0x887A002B => Fault.AccessDenied,
                    0x887A0005 or 0x887A0006 or 0x887A0007 or 0x887A0020 => Fault.DeviceError,
                    _ => Fault.Unknown,
                };
        }
        if (message.Contains("Desktop duplication access denied", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("DXGI_ERROR_ACCESS_DENIED", StringComparison.OrdinalIgnoreCase))
            return Fault.AccessDenied;
        if (message.Contains("DXGI_ERROR_ACCESS_LOST", StringComparison.OrdinalIgnoreCase)) return Fault.AccessLost;
        if (message.Contains("DXGI_ERROR_DEVICE_REMOVED", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("DXGI_ERROR_DEVICE_HUNG", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("DXGI_ERROR_DEVICE_RESET", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("DXGI_ERROR_DRIVER_INTERNAL_ERROR", StringComparison.OrdinalIgnoreCase))
            return Fault.DeviceError;
        return Fault.Unknown;
    }

    private int failures;
    private long graphicsBlockedUntil;
    internal bool UseGraphicsCapture { get; private set; }
    internal long RetryAt { get; private set; }

    internal void Reset()
    {
        failures = 0;
        graphicsBlockedUntil = RetryAt = 0;
        UseGraphicsCapture = false;
    }

    internal int Failed(long now, bool graphics, bool stable, Fault fault)
    {
        // A single frame is not a successful recovery. Measure from the end of
        // the failed attempt, including a slow shutdown, not from its launch.
        if (stable) failures = 0;
        failures = Math.Min(6, failures + 1);
        int delay = Math.Min(30, 1 << (failures - 1));
        RetryAt = now + delay * 1000L;

        // A denied desktop is not a reason to try another API. A lost
        // duplication session on an interactive desktop is. If WGC also
        // fails, give it a rest instead of bouncing between both sources.
        if (graphics) graphicsBlockedUntil = now + 120_000;
        UseGraphicsCapture = !graphics && now >= graphicsBlockedUntil &&
            (fault == Fault.AccessLost || (fault == Fault.Unknown && failures >= 2));
        return delay;
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(IntPtr desktop, int index, out int value, uint size, IntPtr needed);

    // Query only our own desktop. No switches, input hooks or attempts to open
    // a secure desktop. The handle belongs to the calling thread.
    internal static bool IsInputDesktop()
    {
        const int UoiIo = 6;
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        return desktop != IntPtr.Zero &&
            GetUserObjectInformationW(desktop, UoiIo, out int active, sizeof(int), IntPtr.Zero) && active != 0;
    }
}
