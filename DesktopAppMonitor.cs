using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UsageWidget;

public sealed class DesktopAppMonitor
{
    IntPtr window;
    int processId;
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

    public bool IsOpen()
    {
        // A valid cached HWND requires only three native checks. Minimized windows
        // remain visible to IsWindowVisible; hidden/closed windows do not.
        if (window != IntPtr.Zero && IsWindow(window) && IsWindowVisible(window))
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner == processId) return true;
        }
        window = IntPtr.Zero;
        return HasWindow("ChatGPT") || HasWindow("chatgpt-desktop") || HasWindow("Codex");
    }
    bool HasWindow(string name)
    {
        var processes = Process.GetProcessesByName(name);
        try
        {
            foreach (var process in processes)
            {
                try {
                    var handle = process.MainWindowHandle;
                    if (handle == IntPtr.Zero) continue;
                    window = handle; processId = process.Id; return true;
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            return false;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }
}
