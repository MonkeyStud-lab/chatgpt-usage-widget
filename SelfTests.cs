using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UsageWidget;
public static class SelfTests
{
    public static int Run(string[] args)
    {
        int count = 0;
        void Check(bool valid, string message) { if (!valid) throw new Exception(message); count++; }
        UsageSnapshot Parse(string json) { using var doc = JsonDocument.Parse(json); return UsageSnapshot.Parse(doc.RootElement); }
        try
        {
            var future = DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds();
            string bucket = $"{{\"planType\":\"plus\",\"primary\":{{\"usedPercent\":29,\"windowDurationMins\":300,\"resetsAt\":{future}}},\"secondary\":{{\"usedPercent\":5,\"windowDurationMins\":10080,\"resetsAt\":{future}}}}}";
            var s = Parse("{\"accountId\":\"test\",\"rateLimits\":" + bucket + "}");
            Check(s.Plan == "plus" && s.FiveHour?.Remaining == 71 && s.Weekly?.Remaining == 95, "Remaining / plan parsing");
            var mapped = Parse("{\"rateLimits\":{},\"rateLimitsByLimitId\":{\"codex\":" + bucket + "}}");
            Check(mapped.FiveHour?.Remaining == 71, "Multi-bucket priority");
            var emptyCodex = Parse("""
                {"rateLimitsByLimitId":{"codex":{"primary":null,"secondary":null}},
                 "rateLimits":{"limitId":"codex","primary":{"usedPercent":37,"windowDurationMins":10080}}}
                """);
            Check(emptyCodex.Weekly?.DisplayRemaining == 63, "Empty mapped bucket can use an explicit Codex fallback");
            var emptyRestricted = Parse("""
                {"rateLimitsByLimitId":{"codex":{"spendControlReached":true}},
                 "rateLimits":{"limitId":"codex","primary":{"usedPercent":27,"windowDurationMins":10080}}}
                """);
            Check(emptyRestricted.Blocked && emptyRestricted.Weekly?.Remaining == 73, "Fallback keeps a mapped restriction");
            var ambiguous = Parse("""
                {"rateLimitsByLimitId":{"codex":{},"other":{}},
                 "rateLimits":{"primary":{"usedPercent":27,"windowDurationMins":10080}}}
                """);
            Check(ambiguous.Weekly == null, "Never use an unidentified legacy window in a multi-bucket reading");
            var conflicting = Parse("""
                {"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":23,"windowDurationMins":10080}}},
                 "rateLimits":{"limitId":"codex","primary":{"usedPercent":99,"windowDurationMins":10080}}}
                """);
            Check(conflicting.Weekly?.DisplayRemaining == 77, "A usable map wins over a conflicting legacy response");
            var primaryWeek = Parse("""
                {"rateLimitsByLimitId":{"codex":{"planType":"prolite","primary":{
                  "usedPercent":19,"windowDurationMins":10080,"resetsAt":null},"secondary":null}}}
                """);
            Check(primaryWeek.Weekly is { Remaining: 81, Reset: null } && primaryWeek.FiveHour == null, "Weekly-only primary and nullable reset");
            Check(!primaryWeek.CanRotate && primaryWeek.ShowWeekly(true, false), "Skip a missing five-hour row");
            Check(primaryWeek.Weekly?.Countdown == "Reset time unavailable", "A null reset is not the Unix epoch");
            Check(primaryWeek.NextReset(0) == null, "No reset timer without a timestamp");
            var diagnostic = primaryWeek.WeeklyProbe();
            Check(diagnostic.ExitCode == 0 && diagnostic.Report.Contains("weekly remaining=81; weekly used=19") &&
                diagnostic.Report.Contains("weekly reset local=unavailable"), "Probe verifies weekly percentage without a reset timestamp");
            var fullReport = s.WeeklyProbe();
            var resetText = DateTimeOffset.FromUnixTimeSeconds(future).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz");
            Check(fullReport.ExitCode == 0 && fullReport.Report.Contains(resetText) && !fullReport.Report.Contains(s.Account),
                "Probe includes a local reset and omits the account");
            var partial = Parse("""
                {"rateLimitsByLimitId":{},"rateLimits":{"limitId":"codex",
                    "primary":{"usedPercent":null,"windowDurationMins":300},
                    "secondary":{"usedPercent":12.25,"windowDurationMins":10080,"resetsAt":"unknown"}}}
                """);
            Check(partial.FiveHour == null && partial.Weekly is { Remaining: 87.75, Reset: null }, "Malformed sibling and empty map preserve legacy week");
            Check(partial.TrayWindow?.DisplayRemaining == 87, "Fractional quota rounds down consistently");
            Check(partial.WeeklyProbe().Report.Contains("weekly remaining=87; weekly used=13"), "Diagnostic agrees with fractional strip and tray values");
            var unknownWindow = Parse("""
                {"rateLimits":{"primary":{"usedPercent":20,"windowDurationMins":null},
                    "secondary":{"usedPercent":100,"windowDurationMins":10080}}}
                """);
            Check(unknownWindow.FiveHour == null && unknownWindow.Weekly?.Remaining == 0, "Null duration cannot hide an exhausted week");
            Check(Parse("""{"rateLimits":{"primary":{"usedPercent":"0","windowDurationMins":10080}}}""").Weekly == null, "Incorrect percentage type is unavailable");
            bool wrongBucket = false;
            try { Parse("""{"rateLimitsByLimitId":{"other":{}},"rateLimits":{"limitId":"other"}}"""); }
            catch (InvalidDataException) { wrongBucket = true; }
            Check(wrongBucket, "Never substitute a different quota");
            Check(s.CanRotate && s.ShowWeekly(false, false) && !s.ShowWeekly(true, false), "Weekly pinned unless rotation is enabled");
            Check(s.TrayWindow == s.Weekly, "Tray follows weekly even when five-hour remaining is lower");
            var justFive = s with { Weekly = null };
            Check(!justFive.ShowWeekly(false, true) && justFive.TrayWindow == s.FiveHour, "Clearly labeled five-hour fallback");
            Check(justFive.WeeklyProbe().ExitCode == 2 && justFive.WeeklyProbe().Report.Contains("weekly remaining=unavailable"),
                "A five-hour window alone cannot pass the weekly check");
            var expired = s with { Weekly = s.Weekly! with { Reset = 1 } };
            Check(!expired.CanRotate && expired.TrayWindow == null, "Expired week cannot stay in the tray or rotate");
            Check(expired.WeeklyProbe().ExitCode == 2 && expired.WeeklyProbe().Report.Contains("weekly remaining=expired"),
                "Expired data cannot pass the weekly check");
            Check(expired.NextReset(1) == future && expired.NextReset(future) == null, "A passed reset cannot trigger a polling loop");
            Check((s with { Weekly = s.Weekly! with { Reset = future - 1 } }).NextReset(1) == future - 1, "Poll again at earliest reset");
            var defaults = JsonSerializer.Deserialize<Settings>("""{"RefreshSeconds":120,"RotateSeconds":8}""")!;
            Check(!defaults.OnlyWhenDesktopOpen && !defaults.AlternateWindows && defaults.RefreshSeconds == 120, "Migrate old settings to pinned standalone mode");
            Check(new Settings().RefreshSeconds == 60, "New settings refresh every minute");
            Check(Parse("{\"rateLimits\":{}}").FiveHour == null, "Missing data cannot become zero or 100");
            Check(Parse("{\"ordinaryUsageAllowed\":false,\"rateLimits\":" + bucket + "}").Blocked, "Restriction must survive nonzero remaining quota");
            var restricted = Parse("""{"ordinaryUsageAllowed":false,"rateLimits":null,"rateLimitsByLimitId":{}}""");
            Check(restricted.Blocked && restricted.TrayWindow == null && restricted.WeeklyProbe().ExitCode == 2,
                "An account-wide restriction can arrive without a numerical quota");
            var restrictedOther = Parse("""
                {"ordinaryUsageAllowed":false,"rateLimitsByLimitId":{"other":{
                    "primary":{"usedPercent":1,"windowDurationMins":10080}}}}
                """);
            Check(restrictedOther.Blocked && restrictedOther.Weekly == null, "A blocked account cannot borrow another bucket's percentage");
            Check(Parse("{\"rateLimits\":{\"primary\":{\"usedPercent\":130,\"windowDurationMins\":300}}}").FiveHour?.Remaining == 0, "Clamp percent");
            Check(Parse("{\"rateLimits\":{\"primary\":{\"usedPercent\":10,\"windowDurationMins\":15}}}").FiveHour == null, "Do not mislabel unknown windows");
            Check(UsageWindow.State(26) == "Healthy" && UsageWindow.State(25) == "Watch" && UsageWindow.State(10) == "Low", "Threshold boundaries");
            Check(UsageWindow.FormatCountdown(100, DateTimeOffset.FromUnixTimeSeconds(100)) == "Awaiting updated quota", "Expiry must not invent reset");
            var settings = new Settings { Notifications = true };
            var w = new UsageWindow(4, future, 300);
            Check(Alerts.Evaluate(settings, s, w, "5-hour").Count() == 3, "Skipped threshold alerts");
            Check(!Alerts.Evaluate(settings, s, w, "5-hour").Any(), "Deduplicate alerts");
            Check(!Alerts.Evaluate(settings, s, w with { Reset = future - 1 }, "5-hour").Any(), "Ignore a one-second reset correction");
            Check(!Alerts.Evaluate(settings, s, w with { Reset = future + 1 }, "5-hour").Any(), "Ignore a one-second reset delay");
            Check(Alerts.Evaluate(settings, s, w with { Reset = future + 18000 }, "5-hour").Count() == 3, "Rearm new quota window");
            Check(Alerts.Evaluate(settings, s with { Account = "other" }, w, "5-hour").Count() == 3, "Separate accounts keep independent alerts");
            Check(Alerts.Evaluate(settings, s, w, "Weekly").Count() == 3, "Different limits keep independent alerts");
            var persisted = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings))!;
            Check(!Alerts.Evaluate(persisted, s, w with { Reset = future + 2 }, "Weekly").Any(), "Ignore reset drift after restart");
            var boundary = new UsageWindow(25.9, future + 3600, 300);
            Check(Alerts.Evaluate(settings, s, boundary, "5-hour").Single() == 25, "Alert and strip use the same percentage");
            Check(!Alerts.Evaluate(settings, s, w with { Reset = null }, "Weekly").Any(), "Do not notify without a reset key");
            settings.Notifications = false;
            Check(!Alerts.Evaluate(settings, s, w with { Reset = future + 604800 }, "Weekly").Any(), "Notifications off");
            var presence = new AppPresenceState();
            Check(!presence.ShouldShow, "Hidden before app launch");
            Check(presence.Update(true) && presence.ShouldShow, "Show when app opens");
            presence.Hide(); Check(!presence.ShouldShow && !presence.Update(true), "Manual hiding persists while app open");
            presence.Restore(); Check(presence.ShouldShow, "Restore from tray");
            Check(presence.Update(false) && !presence.ShouldShow, "Hide when app closes");
            presence.Hide(); presence.Update(false); presence.Update(true); Check(presence.ShouldShow, "Rearm display on app relaunch");
            CheckCompact(Check);
            var monitors = new[] { new MonitorArea("primary", new System.Drawing.Rectangle(0, 0, 2560, 1440)), new MonitorArea("left", new System.Drawing.Rectangle(-1920, 0, 1920, 1080)) };
            var saved = new SavedPlacement("left", 600, 1036);
            var point = WindowPlacement.Resolve(saved, monitors, "primary", Widget.StripWidth, Widget.StripHeight);
            Check(point.X == -1320 && point.Y == 1036, "Restore secondary monitor including negative coordinates");
            Check(WindowPlacement.Resolve(saved, monitors.Reverse().ToArray(), "primary", Widget.StripWidth, Widget.StripHeight) == point, "Monitor enumeration ordering does not change placement");
            var rearranged = new[] { monitors[0], new MonitorArea("left", new System.Drawing.Rectangle(2560, 100, 1920, 1080)) };
            Check(WindowPlacement.Resolve(saved, rearranged, "primary", Widget.StripWidth, Widget.StripHeight) == new System.Drawing.Point(3160, 1136), "Follow monitor when desktop arrangement changes");
            Check(WindowPlacement.Resolve(saved, new[] { monitors[0] }, "primary", Widget.StripWidth, Widget.StripHeight) == new System.Drawing.Point(600, 1036), "Disconnected monitor gets visible fallback");
            Check(WindowPlacement.Resolve(saved, monitors, "primary", Widget.StripWidth, Widget.StripHeight) == point, "Reconnected monitor restores original preference");
            Check(WindowPlacement.Resolve(new SavedPlacement("left", 1900, 2000), monitors, "primary", Widget.StripWidth, Widget.StripHeight) == new System.Drawing.Point(-Widget.StripWidth, 1036), "Clamp after resolution reduction");
            Check(WindowPlacement.Resolve(new SavedPlacement("left", -50, -50), monitors, "primary", Widget.StripWidth, Widget.StripHeight) == new System.Drawing.Point(-1920, 0), "Clamp negative monitor offsets");
            File.WriteAllText(args.Last(), $"PASS: {count} usage, display, settings, alert and placement checks"); return 0;
        }
        catch (Exception e) { File.WriteAllText(args.Last(), "FAIL: " + e.Message); return 1; }
    }

    static void CheckCompact(Action<bool, string> check)
    {
        check(Widget.StripWidth == 150 && Widget.StripHeight == 44, "Compact dimensions");
        foreach (var palette in new[] { Palette.Dark, Palette.Light })
        {
            check(palette.Usage(26) == palette.Green && palette.Usage(25) == palette.Yellow &&
                palette.Usage(11) == palette.Yellow && palette.Usage(10) == palette.Red, "Ring color thresholds");
        }
        var row = new Row("Weekly");
        var ring = row.Panel.Children.OfType<UsageRing>().Single();
        row.Update(new(25.9, null, 10080), Palette.Dark, null, false);
        check(ring.Remaining == 25, "Ring uses displayed percentage, even without a reset time");
        row.Update(new(70, 1, 10080), Palette.Light, null, false);
        check(ring.Remaining == null, "Expired readings clear the ring");

        // Sample one point per degree along the actual WPF stroke. This catches
        // an inverted sweep, reversed fill or a lost gap at either extreme.
        var sample = new UsageRing();
        sample.Measure(new Size(30, 30));
        sample.Arrange(new Rect(0, 0, 30, 30));
        foreach (int left in new[] { 0, 1, 25, 50, 75, 99, 100 })
        {
            sample.Update(left, Brushes.Black, Brushes.White);
            sample.UpdateLayout();
            const int size = 120;
            var bitmap = new RenderTargetBitmap(size, size, 384, 384, PixelFormats.Pbgra32);
            bitmap.Render(sample);
            var pixels = new byte[size * size * 4];
            bitmap.CopyPixels(pixels, size * 4, 0);
            int mismatches = 0;
            for (int degree = 0; degree < 360; degree++)
            {
                double angle = (degree + 0.5) * Math.PI / 180;
                int x = (int)(60 + 50 * Math.Sin(angle));
                int y = (int)(60 - 50 * Math.Cos(angle));
                bool filled = pixels[4 * (y * size + x)] >= 128;
                if (filled != (degree + 0.5 < left * 3.6)) mismatches++;
            }
            check(mismatches <= 3, $"Clockwise remaining arc at {left}%");
        }
    }
}
