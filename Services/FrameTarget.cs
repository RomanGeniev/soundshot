using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GraphiteCompanion.Services;

internal sealed class FrameTarget
{
    internal readonly record struct Target(int Pid, long Start, string Name, bool Fullscreen = false);
    private readonly int sessionId;
    private Target current, pending;
    private long pendingSince;
    public FrameTarget() { using var self = Process.GetCurrentProcess(); sessionId = self.SessionId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32")] private static extern bool GetClientRect(IntPtr window, out Rect bounds);
    [DllImport("user32")] private static extern bool ClientToScreen(IntPtr window, ref System.Drawing.Point point);

    internal static bool CoversScreen(System.Drawing.Rectangle client, System.Drawing.Rectangle screen) =>
        Math.Abs(client.Left-screen.Left)<=2 && Math.Abs(client.Top-screen.Top)<=2 &&
        Math.Abs(client.Right-screen.Right)<=2 && Math.Abs(client.Bottom-screen.Bottom)<=2;

    private static readonly HashSet<string> shell = new(StringComparer.OrdinalIgnoreCase)
        { "explorer", "dwm", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "LockApp" };
    internal static bool IsCandidate(string name) => !shell.Contains(name);

    public int DesktopPid()
    {
        var processes = Process.GetProcessesByName("dwm");
        try
        {
            foreach (var p in processes)
                if (p.SessionId == sessionId) return p.Id;
        }
        finally { foreach(var p in processes) p.Dispose(); }
        return 0;
    }

    public Target Resolve(MetricRequest request)
    {
        if (!request.Frames) return current = pending = default;
        if (request.ProcessId > 0)
        {
            current = pending = default;
            return Describe(request.ProcessId, request.ProcessStartedTicks) ?? new(0, 0, "Выбранный процесс закрыт");
        }

        var window = GetForegroundWindow();
        GetWindowThreadProcessId(window, out int pid);
        var candidate = pid > 0 && pid != Environment.ProcessId ? Describe(pid, 0) : null;
        if (candidate is { } app && IsCandidate(app.Name))
        {
            using var scope = OverlayDisplay.Physical();
            var origin = new System.Drawing.Point();
            bool fullscreen = GetClientRect(window, out var rect) && ClientToScreen(window,ref origin)
                && OverlayDisplay.Bounds(window) is { } screen
                && CoversScreen(new System.Drawing.Rectangle(origin.X, origin.Y, rect.Right, rect.Bottom), screen);
            candidate = app with { Fullscreen = fullscreen };
        }
        else candidate = new(DesktopPid(), 0, "рабочий стол");
        long now = Environment.TickCount64;
        if (current.Pid == 0) return current = pending = candidate.Value;
        if (candidate != pending) { pending = candidate.Value; pendingSince = now; }
        if (now - pendingSince >= 600) current = candidate.Value;
        return current;
    }

    private static Target? Describe(int pid, long expectedStart)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            var start = p.StartTime.ToUniversalTime().Ticks;
            if (expectedStart != 0 && start != expectedStart) return null;
            return new(pid, start, p.ProcessName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public UIntPtr Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)] public string Name;
    }
    [DllImport("kernel32")] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32",CharSet=CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32",CharSet=CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr handle);

    private Target cachedFamilyRoot;
    private HashSet<int> family = new();
    private long nextFamilyRefresh;
    public HashSet<int> Family(Target root)
    {
        long now = Environment.TickCount64;
        if (root == cachedFamilyRoot && now < nextFamilyRefresh) return family;
        cachedFamilyRoot = root;
        nextFamilyRefresh = now + 2000;
        family = new() { root.Pid };
        if (root.Pid <= 0 || root.Start == 0) return family;
        // Chromium/Electron GPU subprocesses generally share their foreground host's image name.
        // Only follow descendants of this instance. Another application or game launched by it
        // must retain its own identity.
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) return family;
        try
        {
            var entries = new List<(int Id, int Parent)>();
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool valid = Process32FirstW(snapshot, ref entry); valid; valid = Process32NextW(snapshot, ref entry))
                if (string.Equals(entry.Name, root.Name + ".exe", StringComparison.OrdinalIgnoreCase))
                    entries.Add(((int)entry.Id,(int)entry.Parent));
            bool added;
            do
            {
                added = false;
                foreach (var item in entries)
                    if (family.Contains(item.Parent)) added |= family.Add(item.Id);
            }
            while (added);
        }
        finally { CloseHandle(snapshot); }
        return family;
    }
}
