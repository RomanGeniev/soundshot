using System;
using System.Runtime.InteropServices;
using System.Windows.Input;
using DrawingPoint = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace GraphiteCompanion.Controls;

public sealed partial class OverlayWindow
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorState
    {
        public int Size, Flags;
        public IntPtr Handle;
        public DrawingPoint Position;
    }
    [DllImport("user32")] private static extern bool GetCursorInfo(ref CursorState cursor);
    [DllImport("user32")] private static extern bool GetClipCursor(out NativeRect clip);
    [DllImport("user32")] private static extern bool ClipCursor(IntPtr clip);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();

    [DllImport("user32")] private static extern bool GetClientRect(IntPtr window, out NativeRect rect);
    [DllImport("user32")] private static extern bool ClientToScreen(IntPtr window, ref DrawingPoint point);

    private DrawingPoint initialPointer;
    private bool interactivePointer, waitingForAim;

    private static bool HiddenCursor()
    {
        var cursor = new CursorState { Size = Marshal.SizeOf<CursorState>() };
        return GetCursorInfo(ref cursor) && (cursor.Flags & 1) == 0;
    }

    private static bool ConfinedCursor() => GetClipCursor(out var clip) &&
        (clip.Right - clip.Left <= 16 || clip.Bottom - clip.Top <= 16);

    private static bool Near(DrawingPoint point, DrawingPoint center) =>
        Math.Abs(point.X - center.X) <= 8 && Math.Abs(point.Y - center.Y) <= 8;

    private void PreparePointer(Rectangle? foregroundScreen)
    {
        initialPointer = Pointer();
        if (foregroundScreen is not { } bounds) return;
        var center = new DrawingPoint(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        using var physical = Services.OverlayDisplay.Physical();
        var window = GetForegroundWindow();
        bool centered = Near(initialPointer, center);
        if (GetClientRect(window, out var client))
        {
            var clientCenter = new DrawingPoint(client.Right / 2, client.Bottom / 2);
            centered |= ClientToScreen(window, ref clientCenter) && Near(initialPointer, clientCenter);
        }
        interactivePointer = HiddenCursor() || ConfinedCursor() || centered;
        waitingForAim = interactivePointer;
        ShowActivated = interactivePointer;
        if (interactivePointer) Cursor = Cursors.Arrow;
    }

    private void AcquirePointer()
    {
        if (!interactivePointer) return;
        Activate();
        if (GetForegroundWindow() == hwnd && ConfinedCursor()) ClipCursor(IntPtr.Zero);
    }

    private bool BlockPointerPress(int message, IntPtr coordinates)
    {
        if (firstPresentationPending) return true;
        if (!interactivePointer) return false;
        if (GetForegroundWindow() != hwnd || HiddenCursor() || ConfinedCursor())
        {
            initialPointer = Pointer();
            waitingForAim = true;
            AcquirePointer();
            return true;
        }
        if (!waitingForAim) return false;
        long packed = coordinates.ToInt64();
        var point = new DrawingPoint(unchecked((short)packed), unchecked((short)(packed >> 16)));
        using var physical = Services.OverlayDisplay.Physical();
        if (message is not (0x020A or 0x020E) && !ClientToScreen(hwnd, ref point)) return true;
        if (Near(point, initialPointer) || Near(Pointer(), initialPointer)) return true;
        waitingForAim = false;
        return false;
    }
}
