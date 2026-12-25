using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace GraphiteCompanion.Services;

public interface IHoldInput
{
    IntPtr Target { get; }
    bool IsDown(int key);
    bool Send(int key, bool down);
}

public static class HoldKeys
{
    public const int Limit = 8;
    public static bool Allowed(int key) => key is 1 or 2 or 4 or 5 or 6 or 0x20 or >= 0x25 and <= 0x28
        or >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5a or >= 0x60 and <= 0x69
        or 0xa0 or 0xa1 or 0xa2 or 0xa3 or >= 0xba and <= 0xc0 or >= 0xdb and <= 0xde;

    public static int[] Normalize(int[]? keys)
    {
        if (keys == null) return [0x57];
        var clean = keys.Where(Allowed).Distinct().Take(Limit).OrderByDescending(k => k >= 0xa0 && k <= 0xa3).ToArray();
        return clean.SequenceEqual(keys) ? keys : clean;
    }
    public static string Name(int key) => key switch
    {
        1 => "ЛКМ", 2 => "ПКМ", 4 => "СКМ", 5 => "Мышь 4", 6 => "Мышь 5",
        0x20 => "Пробел", 0x25 => "←", 0x26 => "↑", 0x27 => "→", 0x28 => "↓",
        0xa0 => "Shift", 0xa1 => "Правый Shift", 0xa2 => "Ctrl", 0xa3 => "Правый Ctrl",
        >= 0x60 and <= 0x69 => "Num " + (key - 0x60),
        0xba => ";", 0xbb => "=", 0xbc => ",", 0xbd => "-", 0xbe => ".", 0xbf => "/", 0xc0 => "~",
        0xdb => "[", 0xdc => "\\", 0xdd => "]", 0xde => "'",
        _ => ((char)key).ToString()
    };
    public static string Label(int[]? keys) => string.Join(" + ", Normalize(keys).Select(Name));
}

public sealed partial class AutoClickerService
{
    private async Task RunHold(AutoClickerSettings options, IntPtr target, CancellationToken token)
    {
        var keyboard = (IHoldInput)input;
        var acquired = new List<int>();
        try
        {
            await Task.Delay(options.StartDelayMs, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (target == IntPtr.Zero) target = keyboard.Target;
            if (target == IntPtr.Zero || keyboard.Target != target)
                throw new InvalidOperationException("Откройте нужное окно и нажмите клавишу запуска.");
            var keys = options.HeldKeys!;
            if (keys.Any(keyboard.IsDown))
                throw new InvalidOperationException("Отпустите выбранные кнопки перед запуском.");
            if (new[] { 0x12, 0x5b, 0x5c, 0x10, 0x11 }.Any(keyboard.IsDown))
                throw new InvalidOperationException("Отпустите клавиши-модификаторы перед зажимом.");
            foreach (int key in keys)
            {
                token.ThrowIfCancellationRequested();
                if (keyboard.Target != target)
                    throw new InvalidOperationException("Выбранное окно больше не активно.");
                lock (gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (keyboard.IsDown(key) || !keyboard.Send(key, true))
                        throw new InvalidOperationException("Проверьте выбранное окно и доступ к вводу.");
                    acquired.Add(key);
                }
            }
            var elapsed = Stopwatch.StartNew();
            lock (gate) { token.ThrowIfCancellationRequested(); runClock = elapsed; state = state with { Holding = true }; }
            while (!options.TimeLimited || elapsed.Elapsed.TotalSeconds < options.RunSeconds)
            {
                await Task.Delay(20, token).ConfigureAwait(false);
                if (keyboard.Target != target || acquired.Any(k => !keyboard.IsDown(k))) break;
            }
        }
        finally
        {
            // Release precisely the successful downs, including partial starts. Keep
            // going after a rejected key-up so one failure cannot strand the rest.
            acquired.Reverse();
            for (int attempt = 0; acquired.Count != 0 && attempt < 5; attempt++)
            {
                if (attempt != 0) await Task.Delay(30).ConfigureAwait(false);
                foreach (int key in acquired.ToArray())
                {
                    try { if (keyboard.Send(key, false)) acquired.Remove(key); }
                    catch { }
                }
            }
            if (acquired.Count != 0)
                throw new InvalidOperationException("Windows не приняла отпускание. Нажмите и отпустите " + HoldKeys.Label(acquired.ToArray()));
        }
    }
}

public sealed partial class WindowsAutoClickInput : IHoldInput
{
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)]
    private struct Payload
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct HoldEvent { public uint Type; public Payload Data; }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint key, uint mapType);
    [DllImport("user32.dll", EntryPoint = "SendInput", SetLastError = true)]
    private static extern uint SendHold(uint count, HoldEvent[] inputs, int size);

    public IntPtr Target
    {
        get
        {
            var window = GetForegroundWindow();
            GetWindowThreadProcessId(window, out uint pid);
            return pid == 0 || pid == Environment.ProcessId || window == GetShellWindow() ? IntPtr.Zero : window;
        }
    }
    public bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;
    public bool Send(int key, bool down)
    {
        if (!HoldKeys.Allowed(key)) return false;
        HoldEvent item = default;
        if (key < 7)
        {
            if (down)
            {
                if (Cursor() is not { } cursor) return false;
                GetWindowThreadProcessId(WindowFromPhysicalPoint(cursor), out uint under);
                GetWindowThreadProcessId(Target, out uint active);
                if (under == 0 || under != active) return false;
            }
            uint flag = key switch { 1 => 2u, 2 => 8u, 4 => 32u, _ => 128u };
            item.Data.Mouse = new MouseInput { Flags = down ? flag : flag << 1, Data = key >= 5 ? (uint)(key - 4) : 0, Extra = Marker };
        }
        else
        {
            uint scan = MapVirtualKey((uint)key, 4);
            if (scan == 0) return false;
            item.Type = 1;
            item.Data.Keyboard = new KeyboardInput { Scan = (ushort)(scan & 255), Flags = 8u |
                (down ? 0u : 2u) | ((scan & 0xff00) == 0xe000 ? 1u : 0u), Extra = Marker };
        }
        return SendHold(1, [item], Marshal.SizeOf<HoldEvent>()) == 1;
    }
}
