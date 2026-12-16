using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;
using Node.Lib.Processes;
using static GitRepo;

/// <summary>The branch's PR: the cache file a render reads, and the background refresh that writes it.</summary>
internal static class PrCache
{
    internal const long PrTtlSeconds = 90;   // how long a cached PR/checks result stays fresh
    internal const long PrSpawnGuard = 15;   // min seconds between background refresh spawns
    internal const string PrCachePrefix = "claude-sl-pr-";   // the PR cache files in TEMP: <prefix><hash of repo and branch>.json, and its .at stamp
    internal const int RefreshTimeoutMs = 30_000; // the longest a background refresh waits on gh before killing it

    /// <summary>The PR cache file for one branch of one repo, named by a short hash of the two (the remote origin URL and the
    /// branch). Keyed by the repo alone, sessions on two branches of one repo (a flight's worktree beside its main checkout) shared
    /// one file: each refresh wrote its own branch over the other's, so each render found the other branch's entry, showed no PR
    /// and spawned another refresh. <see cref="SweepPrCache"/> takes away the files of branches no longer rendered.</summary>
    internal static string CachePath(string originUrl, string branch)
    {
        string hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(originUrl + "\n" + branch)))[..12];
        return Path.Combine(Path.GetTempPath(), $"{PrCachePrefix}{hash}.json");
    }

    /// <summary>Delete the PR cache files (with their spawn stamps and any temp file a failed write left) that nothing has touched
    /// in a week. Keyed by branch, one is left behind for every branch that was merged and deleted. Run by the background refresh,
    /// never by a render; never throws.</summary>
    internal static void SweepPrCache()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-7);
            foreach (var f in new DirectoryInfo(Path.GetTempPath()).EnumerateFiles(PrCachePrefix + "*"))
            {
                try { if (f.LastWriteTimeUtc < cutoff) { f.Delete(); } } catch { }
            }
        }
        catch { }
    }

    /// <summary>Read the compact PR cache, or null if absent/unreadable. <c>state</c> is the CI rollup, <c>prState</c> the PR's own
    /// open / merged / closed (open in a cache an older build wrote, which did not keep it).</summary>
    internal static (string branch, long? number, string? url, string state, string prState, long ts)? ReadCache(string path)
    {
        try { return File.Exists(path) ? ParseCache(File.ReadAllText(path)) : null; }
        catch { return null; }
    }

    /// <summary>The compact PR cache as text (what <see cref="ReadCache"/> reads from its file), or null if it is not JSON.</summary>
    internal static (string branch, long? number, string? url, string state, string prState, long ts)? ParseCache(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            string branch = r.TryGetProperty("branch", out var b) ? b.GetString() ?? "" : "";
            long? number = r.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt64() : null;
            string? url = r.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            string state = r.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? "none" : "none";
            string prState = r.TryGetProperty("prState", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "open" : "open";
            long ts = r.TryGetProperty("ts", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt64() : 0;
            return (branch, number, url, state, prState, ts);
        }
        catch { return null; }
    }

    /// <summary>The cache entry as bytes: the same fields in the same order as ever, so an older build reads them.</summary>
    internal static byte[] CacheJson((string branch, long? number, string? url, string state, string prState, long ts) e)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("branch", e.branch);
            if (e.number is long num) { w.WriteNumber("number", num); } else { w.WriteNull("number"); }
            if (e.url is not null) { w.WriteString("url", e.url); }
            w.WriteString("state", e.state);
            w.WriteString("prState", e.prState);
            w.WriteNumber("ts", e.ts);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>Write the entry to the cache file: a temp file, then a move over it. Never throws.</summary>
    internal static void WriteCache(string path, (string branch, long? number, string? url, string state, string prState, long ts) e)
    {
        try
        {
            string tmp = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllBytes(tmp, CacheJson(e));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    /// <summary>Spawn this exe detached in --refresh-pr mode (no window, non-blocking).</summary>
    internal static void SpawnRefresh(string repoDir, string branch, string cache)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe is null) { return; }
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                // Not the repo: a folder that is a process's working directory cannot be deleted, and the
                // repo is passed as an argument anyway. Only gh, for its few seconds, runs in it.
                WorkingDirectory = Path.GetTempPath(),
            };
            psi.ArgumentList.Add("--refresh-pr");
            psi.ArgumentList.Add(repoDir);
            psi.ArgumentList.Add(branch);
            psi.ArgumentList.Add(cache);
            StdHandles.KeepFromChildren();   // or Claude Code waits on this refresh for its line
            Process.Start(psi);
        }
        catch { }
    }

    /// <summary>Background mode: query <c>gh</c> for the branch's PR + CI rollup and write the cache.</summary>
    internal static async Task<int> RefreshPr(string repoDir, string branch, string cache, int timeoutMs = 0)
    {
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long? number = null;
        string? url = null;
        string state = "none";
        string prState = "open";
        try
        {
            var psi = new ProcessStartInfo("gh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // A closed stdin and no prompts: gh asking a question nobody can answer would wait forever.
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = repoDir,
            };
            psi.Environment["GH_PROMPT_DISABLED"] = "1";
            // gh is told its repo and run from TEMP, not from the repo folder: a gh that hangs in the kernel (three were found unkillable on
            // 2026-11-09, one of them this call) then pins no worktree. With no GitHub origin it falls back to the folder, as before.
            if (GitHubBase(OriginUrl(repoDir, CommonGitDir(repoDir))) is { } web)
            {
                psi.Environment["GH_REPO"] = web["https://github.com/".Length..];
                psi.WorkingDirectory = Path.GetTempPath();
            }
            foreach (var a in new[] { "pr", "view", branch, "--json", "number,url,state,isDraft,statusCheckRollup" })
            {
                psi.ArgumentList.Add(a);
            }
            // Started contained (Node.Lib): in a kill-on-close job of its own, so gh ends with this process however it ends.
            using var cp = ContainedProcess.Start(psi, new ProcessLimits { DiesWithParent = true });
            cp.StandardInput?.Dispose();
            // Read the pipes and await exit without blocking a thread. timeoutMs <= 0
            // waits indefinitely; a positive timeout cancels the wait and kills gh so a
            // slow/hung call can't hold up the inline cold-cache fetch (or keep the
            // detached --refresh-pr process alive) beyond ~timeoutMs.
            var outTask = new StreamReader(cp.StandardOutput!, Encoding.UTF8).ReadToEndAsync();
            var errTask = new StreamReader(cp.StandardError!, Encoding.UTF8).ReadToEndAsync();
            bool completed = true;
            try
            {
                using var cts = timeoutMs > 0 ? new CancellationTokenSource(timeoutMs) : new CancellationTokenSource();
                await cp.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                completed = false;
                try { cp.Process.Kill(true); } catch { }
            }
            string outp = await outTask;
            await errTask;
            if (completed && cp.Process.ExitCode == 0 && outp.Length > 0)
            {
                using var d = JsonDocument.Parse(outp);
                var r = d.RootElement;
                if (r.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number)
                {
                    number = n.GetInt64();
                    url = r.TryGetProperty("url", out var u) ? u.GetString() : null;
                    state = Rollup(r);
                    // gh's OPEN / MERGED / CLOSED. Given a branch, gh finds its PR in any state and prefers an open
                    // one, so a branch whose PR merged shows that PR until another is opened from it.
                    if (r.TryGetProperty("state", out var ps) && ps.ValueKind == JsonValueKind.String)
                    {
                        prState = ps.GetString()?.ToLowerInvariant() ?? "open";
                    }
                    // An open draft is its own word, as the node's file gives it (PrHeads.Decide); merged and closed are never drafts.
                    if (prState == "open" && r.TryGetProperty("isDraft", out var dr) && dr.ValueKind == JsonValueKind.True)
                    {
                        prState = "draft";
                    }
                }
            }
        }
        catch { }

        WriteCache(cache, (branch, number, url, state, prState, ts));
        SweepPrCache();
        return 0;
    }

    /// <summary>Reduce a <c>gh</c> statusCheckRollup to pass / pending / fail / none.</summary>
    internal static string Rollup(JsonElement r)
    {
        if (!r.TryGetProperty("statusCheckRollup", out var arr) || arr.ValueKind != JsonValueKind.Array) { return "none"; }
        int fail = 0, pending = 0, count = 0;
        foreach (var c in arr.EnumerateArray())
        {
            count++;
            string typ = c.TryGetProperty("__typename", out var t) ? t.GetString() ?? "" : "";
            if (typ == "CheckRun")
            {
                string status = c.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
                if (status != "COMPLETED") { pending++; }
                else
                {
                    string concl = c.TryGetProperty("conclusion", out var cc) ? cc.GetString() ?? "" : "";
                    if (concl is "FAILURE" or "TIMED_OUT" or "STARTUP_FAILURE" or "ACTION_REQUIRED" or "CANCELLED") { fail++; }
                }
            }
            else
            {
                string st = c.TryGetProperty("state", out var s2) ? s2.GetString() ?? "" : "";
                if (st is "FAILURE" or "ERROR") { fail++; }
                else if (st is "PENDING" or "EXPECTED") { pending++; }
            }
        }
        if (count == 0) { return "none"; }
        if (fail > 0) { return "fail"; }
        if (pending > 0) { return "pending"; }
        return "pass";
    }
}
