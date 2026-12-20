# ChatGPT Usage Widget for Windows

The compact Windows widget shows a ring, the percentage of your weekly ChatGPT allowance left, and the reset countdown. Version 1.5.0 keeps the details one hover away and the controls in a right-click menu. It updates while you work in a browser, even with the desktop app closed.

![Compact weekly ring and countdown with sample values](assets/preview.png)

This independent app uses the official Codex client. It is built with C# and .NET 8 WPF.

## Start

1. If you're upgrading, choose **Exit** on the previous widget's tray menu. Version 1.3 can hide its icon when ChatGPT is closed. Reopen ChatGPT to reach the menu, or end only `UsageWidget.exe` in Task Manager.
2. Extract the entire win-x64 portable ZIP into a permanent folder and run `UsageWidget.exe`. Keep the accompanying files together. The portable build includes .NET. To try changes ahead of a release, follow [Build](#build).
3. Install the official Codex client and sign in with ChatGPT. The widget checks PATH and standalone and versioned desktop installs under the local application data folder. You can also choose **Settings → Browse** to select `codex.exe` and **Sign in to Codex** to start the official login flow.

New installations refresh once a minute. Existing installations keep their saved refresh interval, placement, notifications, and startup preference. The desktop-only and alternating display options are off by default, including on upgrade.

If Windows asks about this executable, it is a locally built, unsigned app. Source is provided for inspection and rebuilding. No administrator rights are required for normal operation.

## Controls

- Drag anywhere on the widget to reposition it. It remembers the monitor and position across restarts and display changes. If you disconnect a monitor, the strip moves to the primary display. Reconnecting restores its position unless you dragged it to a new spot.
- The taskbar option snaps the strip vertically only when you drop its center over a taskbar on that monitor. It does not keep pulling the strip to the primary monitor. With no saved position, the initial default is the primary taskbar. Disable taskbar snapping to leave it exactly where you drag it.
- Hover or tap for the plan, limit, percentage used, exact local reset time, last update, and any other available limit. Double-click the widget to open [ChatGPT Settings → Usage](https://chatgpt.com/settings/usage).
- Right-click anywhere on the widget for **Refresh**, **Open ChatGPT Usage**, **Settings**, **Hide widget**, or **Exit**. Hiding keeps the tray updated. Double-click its icon to restore the widget.
- With the widget focused, press **Space** for details, **Esc** to dismiss them, **F5** to refresh, or **Enter** to open ChatGPT Usage.
- Choose **Settings** on the widget or tray menu to set the theme, notifications, startup, placement, executable path, and refresh interval (60, 120, 300 or 600 seconds).
- Enable alternating limits to cycle between weekly and five-hour numbers when both are available. The rotation interval defaults to eight seconds. During rotation, **7d** and **5h** identify the limits. A five-hour-only reading always shows **5h**. The default weekly view omits the extra label. Rotation resumes with the weekly limit when it becomes available again.
- Enable desktop-only mode to pause polling and hide the strip while ChatGPT and Codex desktop windows are closed. The tray stays accessible so you can change settings. Minimized windows still count. Reopening the desktop app refreshes the counter.

## Taskbar integration

The 150 × 44 strip overlays the taskbar without reserving icon space. Drag it to an unused area. It fits a standard 48-pixel taskbar at normal Windows scaling. Floating mode may work better with smaller or vertical taskbars, auto-hide, unusual scaling or full-screen apps.

The ring shows the **remaining** allowance. A full ring means 100% left. As you use the allowance, the colored arc shrinks toward the top. Green means above 25%, yellow means above 10% through 25%, and red means 10% or less. The tray shows weekly percentage left, rounded down. If the account only reports a five-hour limit, the strip and tray use that window. A question mark indicates unavailable or stale data, an exclamation mark indicates an account restriction, and a dash means polling is paused.

Notifications use Windows tray balloons at 25%, 10%, and 5% remaining per window. Alerts use the displayed percentage and are deduplicated per account, reset timestamp, window, and threshold across restarts. Small corrections to the reset time (up to five seconds) do not trigger another alert. A first read already below several thresholds produces one combined notification for the lowest threshold. Windows notification settings can suppress balloons. Alerts require an account identifier and reset timestamp from the server.

## Data source and accuracy

The [Codex app-server](https://learn.chatgpt.com/docs/app-server) provides the account's usage limits. On plans with one allowance shared across ChatGPT and Codex, compare the strip with **Weekly limit** in [ChatGPT Settings → Usage](https://chatgpt.com/settings/usage). The server chooses the reset time, which can fall on any day of the week. The widget cannot count individual messages or show separate model quotas and credit balances.

Each poll starts a hidden `codex app-server --listen stdio://` helper, performs the initialization handshake and calls `account/rateLimits/read` with `excludeResetCreditDetails`. The widget closes the input stream after the read, allows a second for shutdown and stops a stuck helper. The request times out after 30 seconds. The widget makes no inference calls, buys no credits, and never requests a quota reset.

The reader prefers `rateLimitsByLimitId.codex` and accepts a matching or unambiguous legacy `rateLimits` response. If the mapped Codex entry has no usable windows, the fallback must explicitly identify itself as Codex. The widget identifies weekly (10,080 minutes) and five-hour (300 minutes) windows by duration in either slot. It subtracts the reported used percentage from 100, clamps the result to 0–100 and rounds down for display. A missing reset time leaves a valid percentage visible. An absent five-hour reading is normal on a weekly-only plan.

The countdown updates every 15 seconds. At a reset the old percentage disappears and the widget requests a new reading. If the server still reports an expired week, the widget schedules one quick retry before resuming the saved interval. On a failed or empty read, a retained reading is marked **Stale** and the ring goes gray. Hover for the error. Check that Codex is signed in with the same ChatGPT account as the dashboard, then right-click and choose **Refresh**.

### Resource use

A single refresh runs at a time. Increase the interval to reduce helper launches. The widget caches theme brushes and desktop window handles, stops animations when hidden, and only rotates when both windows can be shown. In standalone mode it skips desktop process discovery. It does not save quota snapshots or read conversation logs.

## Local storage and privacy

Preferences, position, and alert deduplication keys live at `%LOCALAPPDATA%\CustomUsageWidget\settings.json`. Alert keys contain the backend's opaque account identifier. The widget stores no email, tokens, passwords, or full server responses. The local Codex process handles credentials and network requests to OpenAI.

Autostart writes only `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\CustomUsageWidget`, with a quoted executable path. Keep the app in a permanent folder. Launching it from a moved folder updates an enabled registration. To remove the app, uncheck Start with Windows, choose Exit, delete its folder, and optionally delete the settings folder. No administrator rights are required. Saved monitor names and offsets are local preferences and are not uploaded.

## Build

Build with a .NET 8 SDK on Windows.

```powershell
dotnet build UsageWidget.csproj -c Release
dotnet publish UsageWidget.csproj -c Release -r win-x64 --self-contained true -o publish
```

The folder-based portable distribution avoids executable self-extraction and is compatible with WPF. Windows x64 is the tested target. Other architectures require a corresponding publish RID and Codex executable.

## Validation

In the extracted folder, run this PowerShell check under your normal Windows profile. For a source build, use the `publish` folder. Both modes exit on completion without opening a persistent widget or changing settings.

```powershell
$exe = (Resolve-Path .\UsageWidget.exe).Path
foreach ($mode in 'self-test', 'probe') {
    $report = Join-Path $env:TEMP ("UsageWidget-$mode-" + [guid]::NewGuid() + ".txt")
    $process = Start-Process -FilePath $exe -ArgumentList @("--$mode", ('"' + $report + '"')) -WindowStyle Hidden -PassThru -Wait
    Write-Output "$mode exit code $($process.ExitCode)"
    if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report }
}
```

`--self-test` runs offline checks, including measuring the rendered WPF ring from empty to full. `--probe` requests live usage and reports the plan code, displayed percentages, weekly reset in local time with UTC offset (when available), and restriction status. Reports omit credentials and account identifiers. Keep the report private.

| Probe exit code | Meaning |
| --- | --- |
| 0 | A current weekly percentage is available. Check the separate `blocked` flag for restrictions. |
| 1 | The helper, connection, response, or report failed. Check the diagnostic and the selected Codex executable. |
| 2 | No current week is available. This includes an expired week, a five-hour-only reading, or an account restriction without a percentage. |

For an end-to-end check, launch `UsageWidget.exe` normally. Compare the strip, tray, and reset countdown with the signed-in dashboard. Watch the tooltip timestamp advance twice at the saved interval, then right-click and choose **Refresh** to check a manual read. A rounded percentage can stay the same across successful polls.

For offline visuals, use `--ui-check preview.png` or `--ui-check --five-hour five-hour.png`. The `--preview` mode shows sample values without polling. Use `--animation-check animation.txt` to test the WPF transition and `--placement-check placement.txt` to verify native capture and restore on connected monitors without saving preferences. Normal operation permits one instance per Windows session.

## License

The widget source is MIT licensed. See LICENSE for details. Install Codex separately. The self-contained package includes Microsoft's .NET runtime and its license and third-party notices. OpenAI and ChatGPT names belong to their respective owners.
