using System;
using Microsoft.Win32;

namespace UsageWidget;
public static class StartupRegistration
{
    const string RunKey = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
    public static void Apply(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue("CustomUsageWidget", "\"" + Environment.ProcessPath + "\"");
        else key.DeleteValue("CustomUsageWidget", false);
    }
}
