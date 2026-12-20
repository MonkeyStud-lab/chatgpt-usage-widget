using System;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace UsageWidget;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--self-test")) return SelfTests.Run(args);
        if (args.Contains("--enable-autostart")) { var s = Settings.Load(); s.StartWithWindows = true; StartupRegistration.Apply(true); s.Save(); return 0; }
        if (args.Contains("--probe"))
        {
            if (args.Length != 2 || args[0] != "--probe" || string.IsNullOrWhiteSpace(args[1])) return 1;
            (int ExitCode, string Report) result;
            try
            {
                var snapshot = new UsageClient().ReadAsync(Settings.Load().CodexPath, CancellationToken.None).GetAwaiter().GetResult();
                result = snapshot.WeeklyProbe();
            }
            catch (Exception e) { result = (1, UsageClient.DescribeFailure(e)); }
            try { File.WriteAllText(args[1], result.Report); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return 1; }
            return result.ExitCode;
        }
        bool preview = args.Contains("--preview") || args.Contains("--ui-check") || args.Contains("--placement-check") || args.Contains("--animation-check");
        using var mutex = new Mutex(true, "Local\\CustomChatGPTUsageWidget", out var first);
        if (!first && !preview)
        {
            MessageBox.Show("Usage Widget is already running. Open its tray icon to show it, or exit the older copy before starting this version.", "ChatGPT Usage");
            return 0;
        }
        var app = new Application { ShutdownMode = preview ? ShutdownMode.OnMainWindowClose : ShutdownMode.OnExplicitShutdown };
        var window = new Widget(preview);
        if (args.Contains("--placement-check")) window.Loaded += (_, _) => window.Dispatcher.BeginInvoke(new Action(() => {
            try {
                int tested = 0;
                foreach (var screen in Forms.Screen.AllScreens) {
                    var test = new Settings { Placement = new SavedPlacement(screen.DeviceName, 50, 50) };
                    WindowPlacement.Restore(window, test);
                    var captured = WindowPlacement.Capture(window)!;
                    if (captured != test.Placement) throw new Exception("Initial monitor placement mismatch.");
                    var persisted = System.Text.Json.JsonSerializer.Deserialize<SavedPlacement>(System.Text.Json.JsonSerializer.Serialize(captured));
                    WindowPlacement.Restore(window, new Settings { Placement = new SavedPlacement(screen.DeviceName, 200, 150) });
                    WindowPlacement.Restore(window, new Settings { Placement = persisted });
                    if (WindowPlacement.Capture(window) != captured) throw new Exception("Restored placement mismatch.");
                    tested++;
                }
                File.WriteAllText(args.Last(), $"PASS: native capture / serialized restore on {tested} connected monitor(s)"); app.Shutdown();
            } catch (Exception e) { File.WriteAllText(args.Last(), "FAIL: " + e.Message); app.Shutdown(1); }
        }), DispatcherPriority.ApplicationIdle);
        if (preview) window.SelectWindow(!args.Contains("--five-hour") && !args.Contains("--animation-check"));
        if (args.Contains("--animation-check")) window.Loaded += (_, _) => {
            window.RotateForTest();
            var check = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
            check.Tick += (_, _) => { check.Stop(); bool passed = window.ShowingWeekly && window.RotationOpacity > .99; File.WriteAllText(args.Last(), passed ? "PASS: WPF fade-out, window switch, fade-in completed" : "FAIL: WPF rotation"); app.Shutdown(passed ? 0 : 1); }; check.Start();
        };
        if (args.Contains("--ui-check")) window.Loaded += (_, _) => window.Dispatcher.BeginInvoke(new Action(() => {
            window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(args.Last()); encoder.Save(file);
            app.Shutdown();
        }), DispatcherPriority.ApplicationIdle);
        if (preview) return app.Run(window);
        app.MainWindow = window;
        app.Startup += (_, _) => window.StartMonitoring();
        return app.Run();
    }
}

public sealed class Widget : Window
{
    readonly Settings settings = Settings.Load();
    readonly UsageClient client = new();
    readonly CancellationTokenSource lifetime = new();
    readonly Forms.NotifyIcon tray = new();
    readonly DispatcherTimer refreshTimer = new();
    readonly DispatcherTimer countdownTimer = new();
    readonly DispatcherTimer presenceTimer = new();
    readonly DispatcherTimer rotateTimer = new();
    readonly AppPresenceState presence = new();
    readonly DesktopAppMonitor appMonitor = new();
    public const int StripWidth = 150, StripHeight = 44;
    readonly Grid rotating = new();
    readonly UsageDetails details = new();
    Palette palette = Palette.Dark;
    Point? dragStart;
    readonly Row five = new("5-hour"), week = new("Weekly");
    readonly bool preview;
    bool busy, exiting, retriedExpiry;
    bool weekly = true;
    long? nextReset;
    bool dragging;
    DateTimeOffset? updated;
    UsageSnapshot? snapshot;
    Drawing.Icon? trayIcon;
    public Widget(bool preview)
    {
        this.preview = preview;
        Title = "ChatGPT Usage"; Width = StripWidth; Height = StripHeight;
        ResizeMode = ResizeMode.NoResize; WindowStyle = WindowStyle.None; AllowsTransparency = true;
        Background = Brushes.Transparent; Topmost = true; ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        rotating.Children.Add(five.Panel);
        rotating.Children.Add(week.Panel);
        five.Panel.Visibility = Visibility.Collapsed;
        Content = new Border {
            CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 0, 7, 0), Child = rotating, Cursor = Cursors.Hand
        };
        details.PlacementTarget = this;
        ToolTip = details;
        ToolTipService.SetShowDuration(this, 30000);
        ContextMenu = BuildMenu();
        ContextMenuOpening += (_, _) => details.IsOpen = false;
        MouseLeftButtonDown += StartDrag;
        MouseMove += ContinueDrag;
        MouseLeftButtonUp += (_, e) => {
            if (dragStart == null) return;
            EndDrag();
            if (e.StylusDevice != null) details.IsOpen = true;
        };
        LostMouseCapture += (_, _) => dragStart = null;
        MouseLeave += (_, _) => details.IsOpen = false;
        Deactivated += (_, _) => details.IsOpen = false;
        IsVisibleChanged += (_, _) => { if (!IsVisible) details.IsOpen = false; };
        KeyDown += (_, e) => {
            switch (e.Key)
            {
                case Key.F5 when !preview: _ = Refresh(); break;
                case Key.Enter when !preview: OpenUsage(); break;
                case Key.Space: details.IsOpen = !details.IsOpen; break;
                case Key.Escape: details.IsOpen = false; break;
                default: return;
            }
            e.Handled = true;
        };
        ApplyTheme();
        Left = settings.Left ?? SystemParameters.WorkArea.Left + 180;
        Top = settings.Top ?? SystemParameters.WorkArea.Bottom - Height - 6;
        Loaded += (_, _) => {
            PositionStrip();
            if (preview)
            {
                var now = DateTimeOffset.UtcNow;
                snapshot = new("plus", "demo", new(71, now.AddMinutes(155).ToUnixTimeSeconds(), 300),
                    new(68, now.AddDays(6).AddHours(3.5).ToUnixTimeSeconds(), 10080), false);
                updated = now;
            }
            Render();
        };
        Closing += (_, e) => { if (!preview && !exiting) { e.Cancel = true; HideWidget(); } };
        StateChanged += (_, _) => { if (!preview && WindowState == WindowState.Minimized) { HideWidget(); WindowState = WindowState.Normal; } };
        rotateTimer.Interval = TimeSpan.FromSeconds(settings.RotateSeconds); rotateTimer.Tick += (_, _) => Rotate();
        if (!preview)
        {
            tray.Text = "ChatGPT usage: connecting"; tray.Icon = Drawing.SystemIcons.Application; tray.Visible = false;
            tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowWidget);
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Show widget", null, (_, _) => Dispatcher.Invoke(ShowWidget));
            menu.Items.Add("Refresh", null, (_, _) => Dispatcher.Invoke(() => _ = Refresh()));
            menu.Items.Add("Open ChatGPT Usage", null, (_, _) => OpenUsage());
            menu.Items.Add("Settings", null, (_, _) => Dispatcher.Invoke(ShowSettings));
            menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(Exit)); tray.ContextMenuStrip = menu;
            tray.BalloonTipClicked += (_, _) => OpenUsage();
            refreshTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(settings.RefreshSeconds, 60, 600)); refreshTimer.Tick += (_, _) => _ = Refresh();
            countdownTimer.Interval = TimeSpan.FromSeconds(15); countdownTimer.Tick += (_, _) => UpdateCountdown();
            presenceTimer.Interval = TimeSpan.FromSeconds(2); presenceTimer.Tick += (_, _) => SyncPresence();
            SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        }
    }
    ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        void Add(string label, Action action, string key = "")
        {
            var item = new MenuItem { Header = label, InputGestureText = key };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (preview) { Add("Close preview", Close); return menu; }
        Add("Refresh", () => _ = Refresh(), "F5");
        Add("Open ChatGPT Usage", OpenUsage, "Enter");
        Add("Settings", ShowSettings);
        menu.Items.Add(new Separator());
        Add("Hide widget", HideWidget);
        Add("Exit", Exit);
        return menu;
    }
    static Button Button(string text, Action action, string tip)
    {
        var b = new Button { Content = text, ToolTip = tip, Padding = new Thickness(3, 0, 3, 0), Margin = new Thickness(2, 0, 0, 0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = Cursors.Hand };
        b.Click += (_, _) => action();
        return b;
    }
    public void StartMonitoring()
    {
        if (settings.StartWithWindows)
        {
            try { StartupRegistration.Apply(true); } catch { details.Message = "Could not update Windows autostart."; }
        }
        tray.Visible = true;
        presenceTimer.Start();
        SyncPresence();
    }
    void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs args) { if (!exiting && settings.Theme == "System") Dispatcher.BeginInvoke(new Action(ApplyTheme)); }
    void OnDisplayChanged(object? sender, EventArgs args) { if (!exiting) Dispatcher.BeginInvoke(new Action(PositionStrip)); }
    void SyncPresence()
    {
        bool changed = presence.Update(!settings.OnlyWhenDesktopOpen || appMonitor.IsOpen());
        if (!presence.Running)
        {
            if (IsVisible) Hide();
            refreshTimer.Stop(); rotateTimer.Stop(); countdownTimer.Stop();
            if (changed || iconKey == "")
            {
                tray.Text = "Usage paused until ChatGPT opens. Right-click for settings.";
                UpdateIcon("–", Palette.Neutral);
            }
            return;
        }
        if (presence.ShouldShow && !IsVisible) { Show(); PositionStrip(); }
        if (changed) { refreshTimer.Start(); countdownTimer.Start(); _ = Refresh(); }
        if (IsVisible && !dragging) WindowPlacement.KeepAbove(this);
    }
    void UpdateCountdown()
    {
        if (!busy && nextReset is long reset && reset <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            nextReset = null;
            _ = Refresh();
        }
        Render();
    }
    void HideWidget() { presence.Hide(); Hide(); rotateTimer.Stop(); if (!preview) SavePosition(); }
    void ShowWidget() { if (!presence.Running && !preview) { ShowSettings(); return; } presence.Restore(); Show(); Render(); PositionStrip(); Activate(); }
    internal void SelectWindow(bool showWeekly)
    {
        weekly = showWeekly;
        five.Panel.Visibility = weekly ? Visibility.Collapsed : Visibility.Visible;
        week.Panel.Visibility = weekly ? Visibility.Visible : Visibility.Collapsed;
    }
    public bool ShowingWeekly => weekly;
    public double RotationOpacity => rotating.Opacity;
    public void RotateForTest() => Rotate();
    void Rotate()
    {
        if (!IsVisible || snapshot?.CanRotate != true || (!preview && !settings.AlternateWindows)) return;
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(250));
        fade.Completed += (_, _) => {
            SelectWindow(!weekly);
            Render();
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250));
            fadeIn.Completed += (_, _) => { rotating.BeginAnimation(OpacityProperty, null); rotating.Opacity = 1; };
            rotating.BeginAnimation(OpacityProperty, fadeIn);
        };
        rotating.BeginAnimation(OpacityProperty, fade);
    }
    void PositionStrip()
    {
        if (preview || dragging) return;
        WindowPlacement.Restore(this, settings);
        Save();
    }
    void StartDrag(object sender, MouseButtonEventArgs e)
    {
        details.IsOpen = false;
        if (e.ClickCount == 2)
        {
            if (!preview) OpenUsage();
            return;
        }
        if (CaptureMouse()) dragStart = e.GetPosition(this);
    }
    void EndDrag()
    {
        dragStart = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }
    void ContinueDrag(object sender, MouseEventArgs e)
    {
        if (dragStart is not Point start) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndDrag(); return; }
        var distance = e.GetPosition(this) - start;
        if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        EndDrag();
        dragging = true;
        try { DragMove(); }
        finally { dragging = false; }
        if (preview) return;
        WindowPlacement.SnapAfterDrag(this, settings);
        SavePosition(true);
    }
    void SavePosition(bool movedByUser = false) {
        // Keep a disconnected display preference so reconnection restores it.
        if (!movedByUser && settings.Placement is { } saved && !Forms.Screen.AllScreens.Any(s => s.DeviceName == saved.MonitorName)) return;
        settings.Left = Left; settings.Top = Top; settings.Placement = WindowPlacement.Capture(this) ?? settings.Placement; Save();
    }
    void Save() { try { settings.Save(); } catch { details.Message = "Could not save local settings."; } }
    async Task Refresh()
    {
        if (busy || preview || !presence.Running) return;
        busy = true;
        var path = settings.CodexPath;
        Render();
        try {
            var reading = await client.ReadAsync(path, lifetime.Token);
            if (exiting || !presence.Running || path != settings.CodexPath) return;
            // Resume on the weekly row when it returns after a five-hour-only reading.
            if (snapshot?.Weekly is not { Expired: false } && reading.Weekly is { Expired: false }) weekly = true;
            snapshot = reading;
            updated = DateTimeOffset.UtcNow;
            var now = updated.Value.ToUnixTimeSeconds();
            nextReset = reading.NextReset(now);
            // The first reply at a reset can still describe the previous window.
            // Give it one quick retry, then fall back to the saved polling interval.
            bool expired = (reading.Weekly ?? reading.FiveHour)?.Expired == true;
            if (expired && !retriedExpiry) nextReset = Math.Min(nextReset ?? long.MaxValue, now + 15);
            retriedExpiry = expired;
            failure = null;
            var alertCount = settings.SentAlerts.Count;
            foreach (var pair in new[] { ("5-hour", snapshot.FiveHour), ("Weekly", snapshot.Weekly) })
            {
                var crossed = Alerts.Evaluate(settings, snapshot, pair.Item2, pair.Item1).ToArray();
                if (crossed.Length > 0 && presence.Running) tray.ShowBalloonTip(7000, "ChatGPT usage", $"{pair.Item1}: {pair.Item2!.DisplayRemaining}% remaining (≤{crossed.Min()}%).", Forms.ToolTipIcon.Warning);
            }
            if (settings.SentAlerts.Count > 200) settings.SentAlerts = settings.SentAlerts.TakeLast(100).ToList();
            if (settings.SentAlerts.Count != alertCount) Save();
        }
        catch (Exception e) { failure = UsageClient.DescribeFailure(e); }
        finally
        {
            busy = false;
            if (!exiting && presence.Running)
            {
                if (path != settings.CodexPath) _ = Refresh();
                else Render();
            }
        }
    }
    string? failure;
    void Render()
    {
        var now = DateTimeOffset.UtcNow;
        bool stale = failure != null || (!preview && updated.HasValue && now - updated.Value > TimeSpan.FromSeconds(settings.RefreshSeconds + 35));
        string? warning = stale ? (updated == null ? "Unavailable" : $"Stale · {updated.Value.ToLocalTime():h:mm tt}") :
            snapshot?.Blocked == true ? "Usage restricted" :
            snapshot == null ? "Checking usage…" : null;
        bool alternate = !preview && settings.AlternateWindows && snapshot?.CanRotate == true;
        if (!preview)
        {
            SelectWindow(snapshot?.ShowWeekly(settings.AlternateWindows, weekly) ?? true);
            if (IsVisible && alternate && !stale) rotateTimer.Start();
            else rotateTimer.Stop();
        }

        var window = weekly ? snapshot?.Weekly : snapshot?.FiveHour;
        if (IsVisible)
            (weekly ? week : five).Update(window, palette, warning, alternate);

        UpdateDetails(window, warning, stale);
        if (!preview) UpdateTray(stale);
    }

    void UpdateDetails(UsageWindow? window, string? warning, bool stale)
    {
        string period = weekly ? "Weekly" : "5-hour";
        string planName = snapshot?.Plan switch
        {
            null or "" or "unknown" => "",
            "prolite" => " Pro",
            "promax" => " Pro Max",
            var name => " " + System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.Replace('_', ' '))
        };
        string remaining = window is { Expired: false } ? $"{window.DisplayRemaining}% left" :
            window?.Expired == true ? "Awaiting reset" : warning ?? "Usage unavailable";
        string used = window is { Expired: false } ? $"{window.DisplayUsed}% used" : "";
        var info = new List<string>();
        if (snapshot?.Blocked == true)
            info.Add(window == null ? "Open ChatGPT Usage" : "Usage restricted · open ChatGPT Usage");
        if (stale && updated.HasValue) info.Add("Stale reading");
        if (failure != null) info.Add(failure);
        if (window is { Expired: false } current)
        {
            info.Add(current.Countdown);
            if (current.Reset is long reset)
                info.Add($"{DateTimeOffset.FromUnixTimeSeconds(reset).ToLocalTime():ddd, MMM d, h:mm tt}");
        }
        if ((weekly ? snapshot?.FiveHour : snapshot?.Weekly) is { Expired: false } other)
            info.Add($"{(weekly ? "5-hour" : "Weekly")} · {other.DisplayRemaining}% left");
        if (preview) info.Add("Preview · sample values");
        else if (busy && updated.HasValue) info.Add("Checking usage…");
        else if (updated.HasValue) info.Add($"Last read {updated.Value.ToLocalTime():h:mm:ss tt}");

        var message = string.Join("\n", info);
        details.Update($"ChatGPT{planName}", $"{period} limit", remaining, used, message);
        var title = $"ChatGPT{planName} · {period} limit";
        AutomationProperties.SetName(this, $"{title}, {remaining}");
        AutomationProperties.SetHelpText(this, $"{title}\n{remaining}{(used == "" ? "" : " · " + used)}\n{message}");
    }

    void UpdateTray(bool stale)
    {
        var percentage = snapshot?.TrayWindow?.DisplayRemaining;
        bool blocked = !stale && snapshot?.Blocked == true;
        string label = blocked ? "!" : stale || percentage == null ? "?" : $"{percentage}";
        string trayPeriod = snapshot?.Weekly == null ? "5-hour" : "Weekly";
        var tooltip = blocked ? "ChatGPT • account usage restricted" : stale ? "ChatGPT • usage stale or unavailable" :
            percentage == null ? "ChatGPT • usage unavailable" : $"ChatGPT • {trayPeriod} · {percentage:0}% remaining";
        tooltip = tooltip[..Math.Min(63, tooltip.Length)]; if (tray.Text != tooltip) tray.Text = tooltip;
        UpdateIcon(label, blocked ? Palette.Dark.Red :
            stale || percentage == null ? Palette.Neutral : Palette.Dark.Usage(percentage.Value));
    }
    string iconKey = "";
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
    void UpdateIcon(string label, SolidColorBrush ink)
    {
        var color = ink.Color;
        if (iconKey == label + color) return;
        iconKey = label + color;
        using var bitmap = new Drawing.Bitmap(32, 32);
        using var g = Drawing.Graphics.FromImage(bitmap); g.Clear(Drawing.Color.FromArgb(24, 30, 40));
        using var brush = new Drawing.SolidBrush(Drawing.Color.FromArgb(color.R, color.G, color.B));
        using var font = new Drawing.Font("Segoe UI", label.Length > 2 ? 11 : 14, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
        using var format = new Drawing.StringFormat { Alignment = Drawing.StringAlignment.Center, LineAlignment = Drawing.StringAlignment.Center };
        g.DrawString(label, font, brush, new Drawing.RectangleF(0, 0, 32, 32), format);
        var handle = bitmap.GetHicon();
        try { var next = (Drawing.Icon)Drawing.Icon.FromHandle(handle).Clone(); tray.Icon = next; trayIcon?.Dispose(); trayIcon = next; } finally { DestroyIcon(handle); }
    }
    void ApplyTheme()
    {
        bool light = settings.Theme == "Light";
        if (settings.Theme == "System") { using var key = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize"); light = key?.GetValue("AppsUseLightTheme") is int n && n == 1; }
        palette = light ? Palette.Light : Palette.Dark;
        var border = (Border)Content;
        border.Background = palette.Background;
        border.BorderBrush = palette.Border;
        details.ApplyTheme(palette);
        if (IsVisible) Render();
    }
    static void OpenUsage() { try { Process.Start(new ProcessStartInfo(UsageClient.DashboardUrl) { UseShellExecute = true }); } catch { } }
    void ShowSettings()
    {
        var dialog = new Window { Title = "Usage Widget settings", Width = 410, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true };
        var p = new StackPanel { Margin = new Thickness(20) }; dialog.Content = p;
        p.Children.Add(new TextBlock { Text = "Appearance", Margin = new Thickness(0, 0, 0, 5) });
        var theme = new ComboBox { ItemsSource = new[] { "System", "Dark", "Light" }, SelectedItem = settings.Theme }; p.Children.Add(theme);
        var notify = new CheckBox { Content = "Notify at 25%, 10%, and 5% remaining", IsChecked = settings.Notifications, Margin = new Thickness(0, 14, 0, 8) }; p.Children.Add(notify);
        var startup = new CheckBox { Content = "Start with Windows", IsChecked = settings.StartWithWindows, Margin = new Thickness(0, 0, 0, 10) }; p.Children.Add(startup);
        var desktop = new CheckBox { Content = "Only show and refresh while ChatGPT or Codex is open", IsChecked = settings.OnlyWhenDesktopOpen, Margin = new Thickness(0, 0, 0, 10) }; p.Children.Add(desktop);
        var dock = new CheckBox { Content = "Place strip over taskbar (drag to a blank area)", IsChecked = settings.DockToTaskbar, Margin = new Thickness(0, 0, 0, 12) }; p.Children.Add(dock);
        var alternate = new CheckBox { Content = "Alternate weekly and 5-hour limits when both exist", IsChecked = settings.AlternateWindows }; p.Children.Add(alternate);
        p.Children.Add(new TextBlock { Text = "Rotation interval (seconds)" });
        var rotation = new ComboBox { ItemsSource = new[] { 3, 5, 8, 10, 15, 30, 60 }, SelectedItem = settings.RotateSeconds }; if (rotation.SelectedItem == null) rotation.SelectedItem = 8; p.Children.Add(rotation);
        rotation.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("IsChecked") { Source = alternate });
        p.Children.Add(new TextBlock { Text = "Refresh interval (seconds)" });
        var interval = new ComboBox { ItemsSource = new[] { 60, 120, 300, 600 }, SelectedItem = settings.RefreshSeconds }; if (interval.SelectedItem == null) interval.SelectedItem = 120; p.Children.Add(interval);
        p.Children.Add(new TextBlock { Text = "Codex executable (blank = auto-detect)", Margin = new Thickness(0, 14, 0, 4) });
        var path = new TextBox { Text = settings.CodexPath }; p.Children.Add(path);
        p.Children.Add(Button("Browse…", () => { var chooser = new OpenFileDialog { Filter = "Codex executable|codex.exe" }; if (chooser.ShowDialog(dialog) == true) path.Text = chooser.FileName; }, "Choose Codex"));
        p.Children.Add(new TextBlock { Text = "Uses your local Codex ChatGPT sign-in. Double-click the strip to check the usage dashboard.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 8) });
        p.Children.Add(Button("Sign in to Codex", () => { try { Process.Start(new ProcessStartInfo(UsageClient.FindCodex(path.Text)) { Arguments = "login", UseShellExecute = true }); } catch (Exception e) { MessageBox.Show(dialog, e.Message); } }, "Opens the official interactive sign-in"));
        p.Children.Add(Button("Save", () => {
            try {
                if (!string.IsNullOrWhiteSpace(path.Text) && (!File.Exists(path.Text) || !path.Text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))) throw new IOException("Choose an existing Codex .exe.");
                if (settings.StartWithWindows != (startup.IsChecked == true))
                {
                    StartupRegistration.Apply(startup.IsChecked == true);
                    settings.StartWithWindows = startup.IsChecked == true;
                }
                if (settings.CodexPath != path.Text.Trim())
                {
                    snapshot = null; updated = null; nextReset = null; retriedExpiry = false; failure = null;
                }
                settings.Theme = (string)theme.SelectedItem; settings.Notifications = notify.IsChecked == true; settings.RefreshSeconds = (int)interval.SelectedItem; settings.CodexPath = path.Text.Trim();
                settings.DockToTaskbar = dock.IsChecked == true; settings.RotateSeconds = (int)rotation.SelectedItem;
                settings.OnlyWhenDesktopOpen = desktop.IsChecked == true; settings.AlternateWindows = alternate.IsChecked == true;
                settings.Save(); refreshTimer.Interval = TimeSpan.FromSeconds(settings.RefreshSeconds); rotateTimer.Interval = TimeSpan.FromSeconds(settings.RotateSeconds);
                ApplyTheme(); dialog.Close();
                if (!preview) { SyncPresence(); if (IsVisible) PositionStrip(); _ = Refresh(); }
            } catch (Exception e) { MessageBox.Show(dialog, "Settings could not be saved: " + e.Message); }
        }, "Save preferences"));
        dialog.ShowDialog();
    }
    void Exit() { exiting = true; lifetime.Cancel(); refreshTimer.Stop(); countdownTimer.Stop(); presenceTimer.Stop(); rotateTimer.Stop(); SystemEvents.UserPreferenceChanged -= OnPreferenceChanged; SystemEvents.DisplaySettingsChanged -= OnDisplayChanged; if (!preview) SavePosition(); tray.Dispose(); trayIcon?.Dispose(); Close(); Application.Current.Shutdown(); }
}
