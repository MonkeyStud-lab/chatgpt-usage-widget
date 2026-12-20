using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UsageWidget;

public record UsageWindow(double Remaining, long? Reset, int? Minutes)
{
    public int DisplayRemaining => (int)Math.Floor(Remaining);
    public bool Expired => Reset is long r && DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= r;
    public string Countdown => Reset is not long r ? "Reset time unavailable" : FormatCountdown(r, DateTimeOffset.UtcNow);
    public static string FormatCountdown(long reset, DateTimeOffset now)
    {
        var left = DateTimeOffset.FromUnixTimeSeconds(reset) - now;
        if (left <= TimeSpan.Zero) return "Awaiting updated quota";
        if (left.TotalMinutes < 1) return "Resets in <1m";
        return left.TotalDays >= 1 ? $"Resets in {(int)left.TotalDays}d {left.Hours}h" : $"Resets in {(int)left.TotalHours}h {left.Minutes}m";
    }
    public static string State(double remaining) => remaining <= 10 ? "Low" : remaining <= 25 ? "Watch" : "Healthy";
}
public record UsageSnapshot(string Plan, string Account, UsageWindow? FiveHour, UsageWindow? Weekly, bool Blocked)
{
    // A weekly-only plan may put the week in primary. Never rotate through a blank row.
    public bool CanRotate => Weekly is { Expired: false } && FiveHour is { Expired: false };
    public bool ShowWeekly(bool alternate, bool currentWeekly) =>
        CanRotate ? !alternate || currentWeekly : Weekly != null || FiveHour == null;
    public UsageWindow? TrayWindow => (Weekly ?? FiveHour) is { Expired: false } w ? w : null;
    public long? NextReset(long now) => new[] { FiveHour?.Reset, Weekly?.Reset }.Where(t => t > now).Min();

    static string Str(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    static bool Object(JsonElement e, string key, out JsonElement value) =>
        e.TryGetProperty(key, out value) && value.ValueKind == JsonValueKind.Object;

    static JsonElement CodexBucket(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Usage response changed.");
        bool hasMap = Object(root, "rateLimitsByLimitId", out var map);
        if (hasMap && Object(map, "codex", out var codex) && Str(codex, "limitId") is "" or "codex")
            return codex;

        // A legacy response can omit limitId. With several buckets, require a positive match.
        if (Object(root, "rateLimits", out var legacy))
        {
            var id = Str(legacy, "limitId");
            if (id == "codex" || (id == "" && (!hasMap || !map.EnumerateObject().Any()))) return legacy;
        }
        throw new InvalidDataException("Work/Codex quota unavailable.");
    }

    public static UsageSnapshot Parse(JsonElement root)
    {
        var bucket = CodexBucket(root);
        UsageWindow? Read(string key)
        {
            // TryGet* still throws on JSON null or on a value of the wrong kind.
            if (!Object(bucket, key, out var w) ||
                !w.TryGetProperty("usedPercent", out var percent) || percent.ValueKind != JsonValueKind.Number ||
                !percent.TryGetDouble(out var used) || !double.IsFinite(used) ||
                !w.TryGetProperty("windowDurationMins", out var mm) || mm.ValueKind != JsonValueKind.Number ||
                !mm.TryGetInt32(out var mins)) return null;
            long? reset = w.TryGetProperty("resetsAt", out var rr) && rr.ValueKind == JsonValueKind.Number &&
                rr.TryGetInt64(out var r) && r >= 0 && r <= 253402300799 ? r : null;
            return new(Math.Clamp(100 - used, 0, 100), reset, mins);
        }
        var windows = new[] { Read("primary"), Read("secondary") };
        var blocked = root.TryGetProperty("ordinaryUsageAllowed", out var allowed) && allowed.ValueKind == JsonValueKind.False;
        blocked |= bucket.TryGetProperty("spendControlReached", out var spend) && spend.ValueKind == JsonValueKind.True;
        blocked |= !string.IsNullOrEmpty(Str(bucket, "rateLimitReachedType"));
        return new(Str(bucket, "planType"), Str(root, "accountId"), windows.FirstOrDefault(w => w?.Minutes == 300), windows.FirstOrDefault(w => w?.Minutes == 10080), blocked);
    }
}

public sealed class UsageClient
{
    static string? BundledExecutable(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return null;
            // Desktop installations use a versioned subfolder, standalone installs use bin directly.
            return Directory.EnumerateDirectories(folder).Prepend(folder)
                .Select(dir => Path.Combine(dir, "codex.exe")).Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static string FindCodex(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured) ? configured : throw new FileNotFoundException("Selected Codex executable is missing.");
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var dir = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            var file = Path.Combine(dir, "codex.exe");
            if (File.Exists(file)) return file;
        }
        // Packaged processes can see a redirected LocalApplicationData rather than the install root.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new[] {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "",
            Path.Combine(profile, "AppData", "Local")
        };
        foreach (var root in roots.Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var file = BundledExecutable(Path.Combine(root, "Programs", "OpenAI", "Codex", "bin"))
                ?? BundledExecutable(Path.Combine(root, "OpenAI", "Codex", "bin"));
            if (file != null) return file;
        }
        throw new FileNotFoundException("Install Codex or choose codex.exe in Settings.");
    }

    static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public async Task<UsageSnapshot> ReadAsync(string path, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var process = new Process { StartInfo = new ProcessStartInfo(FindCodex(path)) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true } };
        process.StartInfo.ArgumentList.Add("app-server");
        process.StartInfo.ArgumentList.Add("--listen");
        process.StartInfo.ArgumentList.Add("stdio://");
        token.ThrowIfCancellationRequested();
        process.Start();
        // Closing the child also unblocks redirected pipe reads on Windows at timeout.
        using var registration = token.Register(() => Stop(process));
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            async Task<JsonElement> Call(int id, string method, object? parameters)
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { id, method, @params = parameters }).AsMemory(), token);
                await process.StandardInput.FlushAsync(token);
                while (true)
                {
                    var line = await process.StandardOutput.ReadLineAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (line == null) throw new IOException("Codex exited before returning usage.");
                    using var doc = JsonDocument.Parse(line);
                    var msg = doc.RootElement;
                    if (msg.ValueKind != JsonValueKind.Object || msg.TryGetProperty("method", out _) ||
                        !msg.TryGetProperty("id", out var responseId) || responseId.ValueKind != JsonValueKind.Number ||
                        !responseId.TryGetInt32(out var number) || number != id) continue;
                    if (msg.TryGetProperty("error", out _)) throw new InvalidDataException("Check Codex sign-in and connection.");
                    if (!msg.TryGetProperty("result", out var result)) throw new InvalidDataException("Usage response changed.");
                    return result.Clone();
                }
            }
            await Call(1, "initialize", new { clientInfo = new { name = "custom_usage_widget", title = "Usage Widget", version = "1.4.0" } });
            await process.StandardInput.WriteLineAsync("{\"method\":\"initialized\"}");
            var result = await Call(2, "account/rateLimits/read", new { excludeResetCreditDetails = true });
            return UsageSnapshot.Parse(result);
        }
        finally
        {
            timeout.Cancel();
            try { await drain.WaitAsync(TimeSpan.FromSeconds(1)); }
            catch (Exception e) when (e is OperationCanceledException or IOException or TimeoutException) { }
        }
    }
}

public sealed class Settings
{
    public string Theme { get; set; } = "System";
    public bool Notifications { get; set; }
    public int RefreshSeconds { get; set; } = 60;
    public bool AlternateWindows { get; set; }
    public bool OnlyWhenDesktopOpen { get; set; }
    public int RotateSeconds { get; set; } = 8;
    public bool DockToTaskbar { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public SavedPlacement? Placement { get; set; }
    public int LayoutVersion { get; set; }
    public string CodexPath { get; set; } = "";
    public double? Left { get; set; }
    public double? Top { get; set; }
    public List<string> SentAlerts { get; set; } = new();
    public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CustomUsageWidget", "settings.json");
    public static Settings Load()
    {
        try {
            var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); s.SentAlerts ??= new();
            if (s.Left is double x && (!double.IsFinite(x) || Math.Abs(x) > 100000)) s.Left = null;
            if (s.Top is double y && (!double.IsFinite(y) || Math.Abs(y) > 100000)) s.Top = null;
            if (s.Theme != "System" && s.Theme != "Dark" && s.Theme != "Light") s.Theme = "System";
            s.RefreshSeconds = Math.Clamp(s.RefreshSeconds, 60, 600); s.CodexPath ??= "";
            s.RotateSeconds = Math.Clamp(s.RotateSeconds, 3, 60);
            if (s.Placement is { } p && (string.IsNullOrEmpty(p.MonitorName) || !double.IsFinite(p.OffsetX) || !double.IsFinite(p.OffsetY) || Math.Abs(p.OffsetX) > 100000 || Math.Abs(p.OffsetY) > 100000)) s.Placement = null;
            if (s.LayoutVersion < 2) { s.Left = null; s.Top = null; s.LayoutVersion = 2; }
            return s;
        }
        catch { return new(); }
    }
    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(FilePath + ".tmp", FilePath, true);
    }
}

// A closed app rearms manual hiding for its next launch. Background renderer
// processes alone do not count as an open desktop window.
public sealed class AppPresenceState
{
    public bool Running { get; private set; }
    public bool ManuallyHidden { get; private set; }
    public bool ShouldShow => Running && !ManuallyHidden;
    public bool Update(bool running) { var changed = Running != running; Running = running; if (!running) ManuallyHidden = false; return changed; }
    public void Hide() => ManuallyHidden = true;
    public void Restore() => ManuallyHidden = false;
}

public static class Alerts
{
    public static IEnumerable<int> Evaluate(Settings settings, UsageSnapshot snapshot, UsageWindow? window, string name)
    {
        if (!settings.Notifications || window == null || window.Expired || window.Reset == null || string.IsNullOrEmpty(snapshot.Account)) yield break;
        foreach (var threshold in new[] { 25, 10, 5 })
        {
            var key = $"{snapshot.Account}:{name}:{window.Reset}:{threshold}";
            if (window.Remaining <= threshold && !settings.SentAlerts.Contains(key)) { settings.SentAlerts.Add(key); yield return threshold; }
        }
    }
}
