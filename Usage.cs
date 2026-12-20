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
    public int DisplayUsed => 100 - DisplayRemaining;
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

    // For a weekly diagnostic a valid five-hour reading alone isn't a successful check.
    public (int ExitCode, string Report) WeeklyProbe()
    {
        static string Remaining(UsageWindow? window) => window switch
        {
            null => "unavailable", { Expired: true } => "expired", _ => window.DisplayRemaining.ToString()
        };
        var week = Weekly is { Expired: false } ? Weekly : null;
        var reset = week?.Reset is long timestamp
            ? DateTimeOffset.FromUnixTimeSeconds(timestamp).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz")
            : "unavailable";
        var plan = string.IsNullOrWhiteSpace(Plan) ? "unknown" : Plan;
        var report = $"Plan={plan}; 5h remaining={Remaining(FiveHour)}; weekly remaining={Remaining(Weekly)}; " +
            $"weekly used={week?.DisplayUsed.ToString() ?? "unavailable"}; weekly reset local={reset}; blocked={Blocked}";
        return (week == null ? 2 : 0, report);
    }

    static string Str(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    static bool Object(JsonElement e, string key, out JsonElement value) =>
        e.TryGetProperty(key, out value) && value.ValueKind == JsonValueKind.Object;

    static JsonElement? CodexBucket(JsonElement root)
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
        return null;
    }

    public static UsageSnapshot Parse(JsonElement root)
    {
        var selected = CodexBucket(root);
        var blocked = root.TryGetProperty("ordinaryUsageAllowed", out var allowed) && allowed.ValueKind == JsonValueKind.False;
        if (selected is not JsonElement bucket)
        {
            if (blocked) return new("", Str(root, "accountId"), null, null, true);
            throw new InvalidDataException("Work/Codex quota unavailable.");
        }
        static UsageWindow? Read(JsonElement bucket, string key)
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
        static bool Restricted(JsonElement bucket) =>
            (bucket.TryGetProperty("spendControlReached", out var spend) && spend.ValueKind == JsonValueKind.True) ||
            !string.IsNullOrEmpty(Str(bucket, "rateLimitReachedType"));

        static UsageWindow?[] Windows(JsonElement bucket) => new[] { Read(bucket, "primary"), Read(bucket, "secondary") };
        var windows = Windows(bucket);
        blocked |= Restricted(bucket);
        // Prefer a single complete reading. Never splice windows from two different snapshots.
        if (!windows.Any(w => w?.Minutes is 300 or 10080) &&
            Object(root, "rateLimits", out var legacy) && Str(legacy, "limitId") == "codex" && !legacy.Equals(bucket))
        {
            bucket = legacy;
            windows = Windows(bucket);
            blocked |= Restricted(bucket);
        }
        return new(Str(bucket, "planType"), Str(root, "accountId"), windows.FirstOrDefault(w => w?.Minutes == 300), windows.FirstOrDefault(w => w?.Minutes == 10080), blocked);
    }
}

public sealed class UsageClient
{
    public const string DashboardUrl = "https://chatgpt.com/settings/usage";
    static readonly string Version = typeof(UsageClient).Assembly.GetName().Version!.ToString(3);

    // Keep server messages, local file paths and account details out of diagnostics.
    public static string DescribeFailure(Exception error) => error switch
    {
        OperationCanceledException => "Timed out. Check connection.",
        FileNotFoundException or InvalidDataException => error.Message,
        UnauthorizedAccessException => "Access denied. Check Codex permissions.",
        System.ComponentModel.Win32Exception => "Cannot start Codex. Check Settings.",
        JsonException => "Invalid response from Codex.",
        IOException => "Codex stopped before returning usage.",
        _ => "Check Codex sign-in and connection."
    };

    static string RpcFailure(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.Object)
        {
            var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString()! : "";
            if (message.Contains("sign in", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("login", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("not authenticated", StringComparison.OrdinalIgnoreCase))
                return "Sign in to Codex with ChatGPT.";
            if (message.Contains("network", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("connection", StringComparison.OrdinalIgnoreCase))
                return "Could not connect. Check network.";
            if (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number &&
                code.TryGetInt32(out var value) && value is -32601 or -32602)
                return "Update Codex to read usage.";
        }
        return "Check Codex sign-in and connection.";
    }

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
                    if (line == null) throw new InvalidDataException(id == 1
                        ? "Codex failed to start. Check access." : "Codex stopped before returning usage.");
                    using var doc = JsonDocument.Parse(line);
                    var msg = doc.RootElement;
                    if (msg.ValueKind != JsonValueKind.Object || msg.TryGetProperty("method", out _) ||
                        !msg.TryGetProperty("id", out var responseId) || responseId.ValueKind != JsonValueKind.Number ||
                        !responseId.TryGetInt32(out var number) || number != id) continue;
                    if (msg.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                        throw new InvalidDataException(RpcFailure(error));
                    if (!msg.TryGetProperty("result", out var result)) throw new InvalidDataException("Usage response changed.");
                    return result.Clone();
                }
            }
            await Call(1, "initialize", new { clientInfo = new { name = "custom_usage_widget", title = "Usage Widget", version = Version } });
            await process.StandardInput.WriteLineAsync("{\"method\":\"initialized\"}".AsMemory(), token);
            var result = await Call(2, "account/rateLimits/read", new { excludeResetCreditDetails = true });
            var snapshot = UsageSnapshot.Parse(result);
            if (!snapshot.Blocked && snapshot.Weekly == null && snapshot.FiveHour == null)
                throw new InvalidDataException("No supported usage window returned.");
            return snapshot;
        }
        catch (IOException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        finally
        {
            // EOF lets Codex close its state database normally. Keep a short bound for stuck helpers.
            try
            {
                process.StandardInput.Close();
                await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(1), token);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or TimeoutException) { }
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
    // The server's absolute reset time can move by a second between consecutive reads.
    // Compare timestamps directly so a move across a minute boundary is harmless.
    static bool AlreadySent(Settings settings, string prefix, long reset, int threshold)
    {
        string suffix = $":{threshold}";
        return settings.SentAlerts.Any(key => key != null && key.Length > prefix.Length + suffix.Length &&
            key.StartsWith(prefix, StringComparison.Ordinal) && key.EndsWith(suffix, StringComparison.Ordinal) &&
            long.TryParse(key.AsSpan(prefix.Length, key.Length - prefix.Length - suffix.Length), out var previous) &&
            previous >= reset - 5 && previous <= reset + 5);
    }

    public static IEnumerable<int> Evaluate(Settings settings, UsageSnapshot snapshot, UsageWindow? window, string name)
    {
        if (!settings.Notifications || window == null || window.Expired || window.Reset is not long reset || string.IsNullOrEmpty(snapshot.Account)) yield break;
        var prefix = $"{snapshot.Account}:{name}:";
        foreach (var threshold in new[] { 25, 10, 5 })
        {
            if (window.DisplayRemaining > threshold || AlreadySent(settings, prefix, reset, threshold)) continue;
            settings.SentAlerts.Add($"{prefix}{reset}:{threshold}");
            yield return threshold;
        }
    }
}
