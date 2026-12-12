using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;

/// <summary>Reads of the Claude Code payload and of the files beside it (settings, the rate-limit copy, times).</summary>
internal static class Payload
{
    /// <summary>Read a nested string property (<c>a.b</c>) from the payload, or null.</summary>
    internal static string? Str(JsonElement root, string a, string b)
        => root.TryGetProperty(a, out var o) && o.ValueKind == JsonValueKind.Object
           && o.TryGetProperty(b, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    /// <summary>Unix seconds of the last activity in this session — the transcript's last-write time,
    /// which advances on every turn and then holds still while the session is idle.
    ///
    /// Falls back to <paramref name="now"/> when there is no readable transcript path: a repaint is
    /// itself activity, so the current time is the honest answer rather than hiding the segment. That
    /// fallback loses the while-you-were-away property, which is why the transcript is preferred.</summary>
    internal static long LastActivity(JsonElement root, long now)
    {
        if (root.TryGetProperty("transcript_path", out var tp) && tp.ValueKind == JsonValueKind.String
            && tp.GetString() is string path && path.Length > 0)
        {
            try
            {
                var wt = File.GetLastWriteTimeUtc(path);
                // A missing file reports 1601-01-01 rather than throwing, so sanity-check the year.
                if (wt.Year > 2000) { return new DateTimeOffset(wt, TimeSpan.Zero).ToUnixTimeSeconds(); }
            }
            catch { /* unreadable path — fall through */ }
        }
        return now;
    }

    /// <summary>Read a nested numeric property (<c>a.b</c>) from the payload, or null.</summary>
    internal static double? Num(JsonElement root, string a, string b)
        => root.TryGetProperty(a, out var o) && o.ValueKind == JsonValueKind.Object
           && o.TryGetProperty(b, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble() : null;

    /// <summary>Read a nested numeric property (<c>a.b</c>) as a long, or null.</summary>
    internal static long? NumL(JsonElement root, string a, string b) => Num(root, a, b) is double d ? (long)d : null;

    /// <summary>Read a Unix-seconds timestamp nested under <c>rate_limits.window.resets_at</c>
    /// (numeric today; also tolerate an ISO-8601 string), or null.</summary>
    internal static long? ResetAt(JsonElement root, string window)
    {
        if (!root.TryGetProperty("rate_limits", out var rl) || rl.ValueKind != JsonValueKind.Object) { return null; }
        if (!rl.TryGetProperty(window, out var w) || w.ValueKind != JsonValueKind.Object) { return null; }
        if (!w.TryGetProperty("resets_at", out var v)) { return null; }
        if (v.ValueKind == JsonValueKind.Number) { return v.GetInt64(); }
        if (v.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(), out var dto)) { return dto.ToUnixTimeSeconds(); }
        return null;
    }

    /// <summary>Read the used-percentage of a rate-limit window, or null.</summary>
    internal static double? UsedPct(JsonElement root, string window)
    {
        if (!root.TryGetProperty("rate_limits", out var rl) || rl.ValueKind != JsonValueKind.Object) { return null; }
        if (!rl.TryGetProperty(window, out var w) || w.ValueKind != JsonValueKind.Object) { return null; }
        return w.TryGetProperty("used_percentage", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    }

    internal static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    /// <summary>Claude Code's config directory: <c>CLAUDE_CONFIG_DIR</c>, else <c>~/.claude</c>.</summary>
    internal static string ConfigDir() => Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    /// <summary>The auto-compact window this machine sets for <paramref name="modelId"/>, in tokens, in Claude Code's order:
    /// <c>CLAUDE_CODE_AUTO_COMPACT_WINDOW</c> (a count, or with k or M; raised to 100000 as Claude Code raises it), else the
    /// user settings' <c>modelSettings.&lt;model&gt;.autoCompactWindow</c>, else their <c>autoCompactWindow</c>. Null for none,
    /// for <c>"auto"</c> (the model's own window, which only the payload says) and when the file cannot be read. A
    /// project's settings and the <c>--autocompact</c> flag are not read here; the payload's figure catches those.</summary>
    internal static long? AutoCompactWindowSetting(string? modelId)
    {
        if (TokenCount(Environment.GetEnvironmentVariable("CLAUDE_CODE_AUTO_COMPACT_WINDOW")) is long fromEnv) { return Math.Max(fromEnv, 100_000); }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(ConfigDir(), "settings.json")),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var settings = doc.RootElement;
            // The payload's id may carry a suffix (claude-opus-5-5[1m]); the settings key the bare id.
            string? id = modelId?.Split('[')[0];
            if (id is not null && settings.TryGetProperty("modelSettings", out var models) && models.ValueKind == JsonValueKind.Object
                && models.TryGetProperty(id, out var model) && model.ValueKind == JsonValueKind.Object && model.TryGetProperty("autoCompactWindow", out var own))
            {
                return own.ValueKind == JsonValueKind.Number ? own.GetInt64() : null;
            }
            return settings.TryGetProperty("autoCompactWindow", out var all) && all.ValueKind == JsonValueKind.Number ? all.GetInt64() : null;
        }
        catch { return null; }
    }

    /// <summary>A token count as Claude Code's settings write one: <c>600000</c>, <c>600k</c>, <c>1M</c>; null for none or nonsense.</summary>
    internal static long? TokenCount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) { return null; }
        string t = text.Trim();
        long unit = 1;
        if (t.EndsWith('k') || t.EndsWith('K')) { unit = 1_000; t = t[..^1]; }
        else if (t.EndsWith('m') || t.EndsWith('M')) { unit = 1_000_000; t = t[..^1]; }
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0 ? (long)(v * unit) : null;
    }

    /// <summary>Copy <c>rate_limits</c> to <c>&lt;config dir&gt;/rate-limits.json</c>, with <c>written_at</c>, for pilot's
    /// dashboard, which has no other way to get it. Rewritten when the figures change or the copy is a minute
    /// old, not on every repaint; written to a temp file and moved over, so a reader never sees half of it.
    /// Never throws: a failed copy must not cost the status line.</summary>
    internal static void CacheRateLimits(JsonElement root, long now)
    {
        if (!root.TryGetProperty("rate_limits", out var rl) || rl.ValueKind != JsonValueKind.Object) { return; }
        string path = Path.Combine(ConfigDir(), "rate-limits.json");
        string tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            if (now - FileMtimeUnix(path) < 60)
            {
                using var old = JsonDocument.Parse(File.ReadAllText(path));
                if (old.RootElement.TryGetProperty("rate_limits", out var prev) && prev.GetRawText() == rl.GetRawText()) { return; }
            }
            using (var fs = File.Create(tmp))
            using (var w = new Utf8JsonWriter(fs))
            {
                w.WriteStartObject();
                w.WritePropertyName("rate_limits");
                rl.WriteTo(w);
                w.WriteNumber("written_at", now);
                w.WriteEndObject();
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    internal static int AsInt(string? s) => int.TryParse(s, out var n) ? n : 0;

    /// <summary>Format a Unix timestamp as a string in <paramref name="tz"/> (the pipeline passes <see cref="TimeZoneInfo.Local"/>; matches the bash <c>date -d @ts</c>).</summary>
    internal static string FmtTime(long ts, string fmt, TimeZoneInfo tz)
        => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(ts), tz).ToString(fmt, CultureInfo.InvariantCulture);

    /// <summary>A file's last-write time as Unix seconds, or 0 if it doesn't exist.</summary>
    internal static long FileMtimeUnix(string path)
    {
        try { return File.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero).ToUnixTimeSeconds() : 0; }
        catch { return 0; }
    }
}
