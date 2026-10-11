using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace UsageWidget;

public sealed record SavedPlacement(string MonitorName, double OffsetX, double OffsetY);
public sealed record MonitorArea(string Name, Drawing.Rectangle Bounds);

public static class WindowPlacement
{
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; public Drawing.Rectangle Bounds => Drawing.Rectangle.FromLTRB(Left, Top, Right, Bottom); }
    delegate bool WindowCallback(IntPtr hwnd, IntPtr parameter);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int length);

    public static Drawing.Point Resolve(SavedPlacement saved, MonitorArea[] monitors, string primary, int width, int height)
    {
        var monitor = monitors.FirstOrDefault(m => m.Name == saved.MonitorName) ?? monitors.FirstOrDefault(m => m.Name == primary) ?? monitors[0];
        return new Drawing.Point(
            (int)Math.Clamp(monitor.Bounds.Left + saved.OffsetX, monitor.Bounds.Left, Math.Max(monitor.Bounds.Left, monitor.Bounds.Right - width)),
            (int)Math.Clamp(monitor.Bounds.Top + saved.OffsetY, monitor.Bounds.Top, Math.Max(monitor.Bounds.Top, monitor.Bounds.Bottom - height)));
    }
    public static SavedPlacement? Capture(Window window)
    {
        if (!GetWindowRect(new WindowInteropHelper(window).Handle, out var r)) return null;
        var screen = Forms.Screen.FromRectangle(r.Bounds);
        return new(screen.DeviceName, r.Left - screen.Bounds.Left, r.Top - screen.Bounds.Top);
    }
    static Drawing.Rectangle? Taskbar(Forms.Screen screen)
    {
        Drawing.Rectangle? found = null;
        EnumWindows((hwnd, _) => {
            var name = new StringBuilder(64); GetClassName(hwnd, name, name.Capacity);
            if ((name.ToString() == "Shell_TrayWnd" || name.ToString() == "Shell_SecondaryTrayWnd") && GetWindowRect(hwnd, out var rect) && screen.Bounds.IntersectsWith(rect.Bounds)) { found = rect.Bounds; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
    static void Move(Window window, Drawing.Point point) => SetWindowPos(new WindowInteropHelper(window).Handle, new IntPtr(-1), point.X, point.Y, 0, 0, 0x0011);
    public static void Restore(Window window, Settings settings)
    {
        if (!GetWindowRect(new WindowInteropHelper(window).Handle, out var current)) return;
        if (settings.Placement is { } saved)
        {
            var screens = Forms.Screen.AllScreens;
            Move(window, Resolve(saved, screens.Select(s => new MonitorArea(s.DeviceName, s.Bounds)).ToArray(), Forms.Screen.PrimaryScreen!.DeviceName, current.Bounds.Width, current.Bounds.Height));
            return;
        }
        // Migrate existing absolute coordinates before choosing a new default.
        if (settings.Left != null && settings.Top != null && Forms.Screen.AllScreens.Any(s => s.Bounds.Contains(current.Bounds))) { settings.Placement = Capture(window); return; }
        var screen = Forms.Screen.PrimaryScreen!;
        var taskbar = settings.DockToTaskbar ? Taskbar(screen) : null;
        var y = taskbar is { } bar && bar.Width > bar.Height ? bar.Top + Math.Max(0, (bar.Height - current.Bounds.Height) / 2) : screen.WorkingArea.Bottom - current.Bounds.Height - 6;
        Move(window, new Drawing.Point(screen.Bounds.Left + 180, y));
        settings.Placement = Capture(window);
    }
    public static void SnapAfterDrag(Window window, Settings settings)
    {
        if (!settings.DockToTaskbar || !GetWindowRect(new WindowInteropHelper(window).Handle, out var current)) return;
        var taskbar = Taskbar(Forms.Screen.FromRectangle(current.Bounds));
        if (taskbar is { } bar && bar.Width > bar.Height && bar.Contains(new Drawing.Point(current.Left + current.Bounds.Width / 2, current.Top + current.Bounds.Height / 2)))
            Move(window, new Drawing.Point(current.Left, bar.Top + Math.Max(0, (bar.Height - current.Bounds.Height) / 2)));
    }
    public static void KeepAbove(Window window) => SetWindowPos(new WindowInteropHelper(window).Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0013);
}
