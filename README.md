# ChatGPT Usage Widget for Windows

An always-on-top Windows strip showing how much of your weekly ChatGPT Work/Codex allowance you've used, how much is left, and when it resets. Version 1.4 pins the weekly counter by default. You can use it while working in a browser, even with the desktop app closed.

![Weekly usage strip with sample values](assets/preview.png)

This independent app uses the official Codex client. It is built with C# and .NET 8 WPF.

## Start

1. If you're upgrading, choose **Exit** on the previous widget's tray menu. Version 1.3 can hide its icon when ChatGPT is closed. Reopen ChatGPT to reach the menu, or end only `UsageWidget.exe` in Task Manager.
2. Extract the entire win-x64 portable ZIP into a permanent folder and run `UsageWidget.exe`. Keep the accompanying files together. The portable build includes .NET. To try changes ahead of a release, follow [Build](#build).
3. Install the official Codex client and sign in with ChatGPT. The widget checks PATH and standalone and versioned desktop installs under the local application data folder. You can also choose **Settings → Browse** to select `codex.exe` and **Sign in to Codex** to start the official login flow.

New installations refresh once a minute. Existing installations keep their saved refresh interval, placement, notifications, and startup preference. The new desktop-only and alternating display options are off by default, including on upgrade.

If Windows asks about this executable, it is a locally built, unsigned app. Source is provided for inspection and rebuilding. No administrator rights are required for normal operation.

## Controls

- Drag the ChatGPT title or empty border to reposition the widget. It remembers the monitor and position across restarts and display changes. If you disconnect a monitor, the strip moves to the primary display. Reconnecting restores its position unless you dragged it to a new spot.
- The taskbar option snaps the strip vertically only when you drop its center over a taskbar on that monitor. It does not keep pulling the strip to the primary monitor. With no saved position, the initial default is the primary taskbar. Disable taskbar snapping to leave it exactly where you drag it.
- Click **↻** to read the current allowance immediately. Hover for the last update, local reset time, and any five-hour reading. Double-click the usage row to open the [usage dashboard](https://chatgpt.com/codex/settings/usage).
- Click **−** to hide the strip while the tray keeps updating. Double-click the tray icon to restore it. Right-click for refresh, settings, and exit.
- Choose **⚙** to set the theme, notifications, startup, placement, executable path, and refresh interval (60, 120, 300 or 600 seconds).
- Enable alternating limits to cycle between weekly and five-hour numbers when both are available. The rotation interval defaults to eight seconds. A single available window stays on screen with its own label.
- Enable desktop-only mode to pause polling and hide the strip while ChatGPT and Codex desktop windows are closed. The tray stays accessible so you can change settings. Minimized windows still count. Reopening the desktop app refreshes the counter.

## Taskbar integration

The 344 × 44 strip overlays the taskbar without reserving icon space. Drag it to an unused area. It fits a standard 48-pixel taskbar at normal Windows scaling. Floating mode may work better with smaller or vertical taskbars, auto-hide, unusual scaling or full-screen apps.

The bar tracks **remaining** allowance. Green means above 25%, yellow means above 10% through 25%, and red means 10% or less. The tray shows weekly percentage left, rounded down. If the account only reports a five-hour limit, the strip and tray use that window. A question mark indicates unavailable or stale data, an exclamation mark indicates an account restriction, and a dash means polling is paused.

Notifications use Windows tray balloons at 25%, 10%, and 5% remaining per window. They are deduplicated per account, reset timestamp, window, and threshold across restarts. A first read already below several thresholds produces one combined notification for the lowest threshold. Windows notification settings can suppress balloons. Alerts require an account identifier and reset timestamp from the server.

## Data source and accuracy

The [Codex app-server](https://learn.chatgpt.com/docs/app-server) provides the account's Work/Codex usage allowance. This is a percentage of the server's quota window, which can reset on any day of the week. The widget cannot count every ChatGPT message or show separate model quotas and credit balances.

Each poll starts a hidden `codex app-server --listen stdio://` helper, performs the initialization handshake and calls `account/rateLimits/read` with `excludeResetCreditDetails`. The helper closes after the read and has a 30-second timeout. The widget makes no inference calls, buys no credits, and never requests a quota reset.

The reader prefers `rateLimitsByLimitId.codex` and accepts a matching or unambiguous legacy `rateLimits` response. It identifies the weekly (10,080 minutes) and five-hour (300 minutes) windows by duration in either slot. Remaining percentage is 100 minus the reported used percentage, clamped to 0–100. A missing reset time leaves a valid percentage visible. Missing or malformed percentages and unknown durations do not become invented readings.

The countdown updates every 15 seconds. At a reset the old percentage disappears and the widget requests a new reading. If the server still reports the previous window, normal polling continues. On a failed refresh a retained reading is marked **Stale** and the bar goes gray. Hover for the error. Check that Codex is signed in with the same ChatGPT account as the dashboard, then retry with **↻**.

### Resource use

A single refresh runs at a time. Increase the interval to reduce helper launches. The widget caches theme brushes and desktop window handles, stops animations when hidden, and only rotates when both windows can be shown. In standalone mode it skips desktop process discovery. It does not save quota snapshots or read conversation logs.

## Local storage and privacy

Preferences, position, and alert deduplication keys live at `%LOCALAPPDATA%\CustomUsageWidget\settings.json`. Alert keys contain the backend's opaque account identifier. The widget stores no email, tokens, passwords, or full server responses. The local Codex process handles credentials and network requests to OpenAI.

Autostart writes only `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\CustomUsageWidget`, with a quoted executable path. Keep the app in a permanent folder; launching it from a moved folder updates an enabled registration. To remove the app, uncheck Start with Windows, choose Exit, delete its folder, and optionally delete the settings folder. No administrator rights are required. Saved monitor names and offsets are local preferences and are not uploaded.

## Build

Build with a .NET 8 SDK on Windows.

```powershell
dotnet build UsageWidget.csproj -c Release
dotnet publish UsageWidget.csproj -c Release -r win-x64 --self-contained true -o publish
```

The folder-based portable distribution avoids executable self-extraction and is compatible with WPF. Windows x64 is the tested target. Other architectures require a corresponding publish RID and Codex executable.

## Validation

```powershell
./bin/Release/net8.0-windows/UsageWidget.exe --self-test tests.txt
./bin/Release/net8.0-windows/UsageWidget.exe --probe probe.txt
./bin/Release/net8.0-windows/UsageWidget.exe --ui-check preview.png
./bin/Release/net8.0-windows/UsageWidget.exe --ui-check --five-hour five-hour-preview.png
./bin/Release/net8.0-windows/UsageWidget.exe --preview --animation-check animation.txt
./bin/Release/net8.0-windows/UsageWidget.exe --placement-check placement.txt
```

`--self-test` checks quota selection, nullable fields, weekly-only plans, reset handling, settings migration, alerts, window visibility, and monitor placement. `--probe` requests live usage and writes a short result without account identifiers or credentials. Compare the weekly percentage with the signed-in usage dashboard.

`--ui-check` renders sample data to PNG. `--preview` shows sample data without polling. `--animation-check` tests the WPF transition, and `--placement-check` verifies native capture and restore on connected monitors without saving preferences. Normal operation permits one instance per Windows session.

## License

The widget source is MIT licensed. See LICENSE for details. Install Codex separately. The self-contained package includes Microsoft's .NET runtime and its license and third-party notices. OpenAI and ChatGPT names belong to their respective owners.
