using System;
using System.IO;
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
using System.Windows.Interop;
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
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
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
    readonly Grid rotating = new() { Background = Brushes.Transparent, Cursor = Cursors.Hand };
    readonly TextBlock plan = new(), status = new(), scope = new();
    readonly StackPanel root = new();
    readonly Row five = new("5-hour"), week = new("Weekly");
    readonly bool preview;
    bool busy, exiting, retriedExpiry;
    bool weekly = true;
    long? nextReset;
    bool dragging;
    bool? appliedLightTheme;
    DateTimeOffset? updated;
    UsageSnapshot? snapshot;
    Drawing.Icon? trayIcon;
    public Widget(bool preview)
    {
        this.preview = preview;
        Title = "ChatGPT Usage"; Width = 344; Height = 44;
        ResizeMode = ResizeMode.NoResize; WindowStyle = WindowStyle.None; AllowsTransparency = true;
        Background = Brushes.Transparent; Topmost = true; ShowInTaskbar = false;
        var border = new Border { CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), Padding = new Thickness(7, 3, 7, 3), Child = root };
        Content = border;
        var header = new DockPanel { Height = 16 };
        var hide = Button("−", HideWidget, "Hide until restored from tray"); DockPanel.SetDock(hide, Dock.Right); header.Children.Add(hide);
        var gear = Button("⚙", ShowSettings, "Settings"); DockPanel.SetDock(gear, Dock.Right); header.Children.Add(gear);
        var refresh = Button("↻", () => _ = Refresh(), "Refresh usage"); DockPanel.SetDock(refresh, Dock.Right); header.Children.Add(refresh);
        var heading = new StackPanel { Orientation = Orientation.Horizontal };
        plan.FontSize = 12; plan.FontWeight = FontWeights.SemiBold; plan.Text = "ChatGPT"; heading.Children.Add(plan);
        scope.Text = "Plan usage"; scope.FontSize = 9; scope.VerticalAlignment = VerticalAlignment.Center; scope.Margin = new Thickness(7, 0, 0, 0); heading.Children.Add(scope); header.Children.Add(heading); root.Children.Add(header);
        header.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is TextBlock) DragStrip(); };
        rotating.Children.Add(five.Panel); rotating.Children.Add(week.Panel); five.Panel.Visibility = Visibility.Collapsed; root.Children.Add(rotating);
        border.ToolTip = status;
        rotating.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) OpenUsage(); };
        border.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource == border) DragStrip(); };
        ApplyTheme();
        Left = settings.Left ?? SystemParameters.WorkArea.Left + 180;
        Top = settings.Top ?? SystemParameters.WorkArea.Bottom - Height - 6;
        Loaded += (_, _) => {
            PositionStrip();
            if (preview) { snapshot = new("plus", "demo", new(71, DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeSeconds(), 300), new(95, DateTimeOffset.UtcNow.AddDays(6).ToUnixTimeSeconds(), 10080), false); updated = DateTimeOffset.UtcNow; Render(); return; }
            Render();
        };
        Closing += (_, e) => { if (!exiting) { e.Cancel = true; HideWidget(); } };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) { HideWidget(); WindowState = WindowState.Normal; } };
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
    static Button Button(string text, Action action, string tip)
    {
        var b = new Button { Content = text, ToolTip = tip, Padding = new Thickness(3, 0, 3, 0), Margin = new Thickness(2, 0, 0, 0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = Cursors.Hand };
        if (text.Length == 1) AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => action();
        return b;
    }
    public void StartMonitoring()
    {
        if (settings.StartWithWindows)
        {
            try { StartupRegistration.Apply(true); } catch { status.Text = "Could not update Windows autostart."; }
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
                UpdateIcon("–", "#94A3B8");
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
    void DragStrip() { dragging = true; try { DragMove(); } finally { dragging = false; } WindowPlacement.SnapAfterDrag(this, settings); SavePosition(true); }
    void SavePosition(bool movedByUser = false) {
        // Keep a disconnected display preference so reconnection restores it.
        if (!movedByUser && settings.Placement is { } saved && !Forms.Screen.AllScreens.Any(s => s.DeviceName == saved.MonitorName)) return;
        settings.Left = Left; settings.Top = Top; settings.Placement = WindowPlacement.Capture(this) ?? settings.Placement; Save();
    }
    void Save() { try { settings.Save(); } catch { status.Text = "Could not save local settings."; } }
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
        bool stale = failure != null || (updated.HasValue && now - updated.Value > TimeSpan.FromSeconds(settings.RefreshSeconds + 35));
        string lastRead = updated?.ToLocalTime().ToString("h:mm:ss tt") ?? "";
        string? warning = stale ? (updated == null ? failure : $"Stale · last read {lastRead}") :
            snapshot?.Blocked == true ? "Usage restricted · open Usage" :
            (snapshot?.Weekly ?? snapshot?.FiveHour)?.Expired == true ? "Awaiting updated quota" : null;
        if (!preview)
        {
            SelectWindow(snapshot?.ShowWeekly(settings.AlternateWindows, weekly) ?? true);
            if (IsVisible && settings.AlternateWindows && snapshot?.CanRotate == true && !stale) rotateTimer.Start();
            else rotateTimer.Stop();
        }
        if (IsVisible)
        {
            var planName = snapshot?.Plan switch
            {
                null or "" or "unknown" => "",
                "prolite" => "Pro",
                "promax" => "Pro Max",
                var name => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.Replace('_', ' '))
            };
            plan.Text = ("ChatGPT " + planName).TrimEnd();
            var window = weekly ? snapshot?.Weekly : snapshot?.FiveHour;
            var row = weekly ? week : five;
            row.Update(window, warning ?? (snapshot == null ? "Checking usage…" : null));
        }
        if (preview) { status.Text = "Preview • sample values"; return; }
        status.Text = failure ?? (busy ? "Checking usage…" : warning ?? $"Updated {lastRead}");
        if (failure != null && updated != null) status.Text += $"\nLast read {lastRead}";
        if (snapshot?.Weekly is { Expired: false, Reset: long reset })
            status.Text += $"\nWeekly reset {DateTimeOffset.FromUnixTimeSeconds(reset).ToLocalTime():ddd, MMM d, h:mm tt}";
        if (snapshot?.FiveHour is { Expired: false } fiveHour) status.Text += $"\n5-hour · {fiveHour.DisplayRemaining}% left";
        AutomationProperties.SetHelpText(this, status.Text);

        var percentage = snapshot?.TrayWindow?.DisplayRemaining;
        bool blocked = !stale && snapshot?.Blocked == true;
        string label = blocked ? "!" : stale || percentage == null ? "?" : $"{percentage}";
        string period = snapshot?.Weekly == null ? "5-hour" : "Weekly";
        var tooltip = blocked ? "ChatGPT • account usage restricted" : stale ? "ChatGPT • usage stale or unavailable" :
            percentage == null ? "ChatGPT • usage unavailable" : $"ChatGPT • {period} · {percentage:0}% remaining";
        tooltip = tooltip[..Math.Min(63, tooltip.Length)]; if (tray.Text != tooltip) tray.Text = tooltip;
        UpdateIcon(label, blocked ? "#F87171" : stale || percentage == null ? "#94A3B8" : Row.Color(percentage.Value));
    }
    string iconKey = "";
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
    void UpdateIcon(string label, string color)
    {
        if (iconKey == label + color) return; iconKey = label + color;
        using var bitmap = new Drawing.Bitmap(32, 32);
        using var g = Drawing.Graphics.FromImage(bitmap); g.Clear(Drawing.Color.FromArgb(24, 30, 40));
        using var brush = new Drawing.SolidBrush(Drawing.ColorTranslator.FromHtml(color));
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
        if (appliedLightTheme == light) return; appliedLightTheme = light;
        var foreground = light ? Palette.LightForeground : Palette.DarkForeground;
        var border = (Border)Content;
        border.Background = light ? Palette.LightBackground : Palette.DarkBackground;
        border.BorderBrush = light ? Palette.LightBorder : Palette.DarkBorder;
        void Paint(DependencyObject d) { if (d is TextBlock t) t.Foreground = foreground; if (d is Button b) b.Foreground = foreground; for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) Paint(VisualTreeHelper.GetChild(d, i)); }
        Paint(border); scope.Opacity = .65; status.Opacity = .65;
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

public sealed class Row
{
    public StackPanel Panel { get; } = new();
    readonly TextBlock value = new(), reset = new(); readonly ProgressBar bar = new();
    readonly string title;
    public Row(string title)
    {
        this.title = title;
        var top = new Grid { Height = 15 }; top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(113) }); top.ColumnDefinitions.Add(new ColumnDefinition());
        value.FontSize = 10; value.FontWeight = FontWeights.SemiBold; top.Children.Add(value);
        reset.FontSize = 9; reset.Opacity = .65; reset.TextAlignment = TextAlignment.Right; reset.TextTrimming = TextTrimming.CharacterEllipsis; Grid.SetColumn(reset, 1); top.Children.Add(reset); Panel.Children.Add(top);
        bar.Height = 3; bar.Maximum = 100; bar.Margin = new Thickness(0, 1, 0, 0); bar.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(62, 72, 88)); bar.BorderThickness = new Thickness(0); Panel.Children.Add(bar); Update(null);
    }
    public static string Color(double value) => value <= 10 ? "#F87171" : value <= 25 ? "#FBBF24" : "#34D399";
    public void Update(UsageWindow? w, string? warning = null)
    {
        if (w?.Expired == true) { w = null; warning ??= "Awaiting updated quota"; }
        value.Text = title + " · " + (w == null ? "—" : $"{w.DisplayRemaining}% left");
        bar.Value = w?.Remaining ?? 0;
        bar.Foreground = w == null || warning != null ? Palette.Neutral : Palette.Usage(w.DisplayRemaining);
        reset.Text = warning ?? (w == null ? "Window unavailable" : $"{w.DisplayUsed}% used · {w.Countdown}");
    }
}
