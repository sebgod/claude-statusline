using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Node.Lib.Processes;

/// <summary>
/// A release build replaces itself with a newer release, in the background and never in a render.
/// <list type="number">
/// <item>A render that finds the last check an hour old or more starts this exe with <c>--self-update</c>, detached, as it
/// starts a PR refresh (<see cref="SpawnIfDue"/>).</item>
/// <item>That run (<see cref="RunAsync"/>) reads the latest release's tag from where github.com's <c>releases/latest</c>
/// redirects, as <c>update.sh --release</c> does. When it is newer than this build, it downloads the release's exe for this
/// architecture beside this one as <c>statusline.new.exe</c>, checks it against the release's <c>SHA256SUMS</c>, and has it
/// draw a line from a sample payload, as the release workflow's smoke test does.</item>
/// <item>Then the swap. Windows will not overwrite or delete an exe while it runs, and every render runs this one, but it will
/// rename one: this exe becomes <c>statusline.exe.old</c> and the new one takes its name. The next repaint runs the new
/// one, through the same path in settings.json. The <c>.old</c> is deleted at the next check, once no render runs it. One that
/// a hung render still runs at the next swap is renamed aside (<see cref="MoveOldAside"/>) rather than holding the swap back,
/// and is deleted at a later check, once that render is gone.</item>
/// </list>
/// Only a release build does any of this. The release workflow builds 1.0.&lt;run&gt;; a local build (update.sh, dotnet
/// publish) is 1.0.0, so a build of your own is never replaced behind your back. <c>update.sh --release</c> puts a release
/// build back. Each check's outcome is a line in <c>statusline.update.txt</c> beside the exe (its last 50).
/// </summary>
internal static class SelfUpdate
{
    public const string Flag = "--self-update";

    /// <summary>The longest a check may run, the download included, before the watchdog ends it.</summary>
    public const int BudgetMs = 180_000;

    private const string Repo = "https://github.com/sebgod/claude-statusline";
    private const string NewName = "statusline.new.exe";
    private const string LogName = "statusline.update.txt";
    private const string LockName = "statusline.update.lock";
    private static readonly TimeSpan Every = TimeSpan.FromHours(1);

    /// <summary>This build's version: the release workflow's <c>-p:Version</c>, 1.0.&lt;run&gt;; 1.0.0 for a local build.</summary>
    public static Version Current { get; } = Assembly.GetEntryAssembly()?.GetName().Version is { Build: >= 0 } v
        ? new Version(v.Major, v.Minor, v.Build)
        : new Version(1, 0, 0);

    /// <summary>The exe that may replace itself: this one, when it is a release build on Windows and not a download being
    /// tried out (<see cref="DrawsALine"/> runs it); else null.</summary>
    private static string? Installed()
        => OperatingSystem.IsWindows() && Current.Build > 0 && Environment.ProcessPath is { } exe
           && !Path.GetFileName(exe).Equals(NewName, StringComparison.OrdinalIgnoreCase)
            ? exe
            : null;

    /// <summary>Render side: start a check when the last one began an hour ago or more. Costs a render one file time when no
    /// check is due; never throws.</summary>
    public static void SpawnIfDue()
    {
        if (Installed() is not { } exe) { return; }
        try
        {
            string log = Path.Combine(Path.GetDirectoryName(exe)!, LogName);
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(log) < Every) { return; }   // a missing file reads as 1601
            // Stamped before the start, so the renders of the next hour start no second check.
            if (!File.Exists(log)) { File.WriteAllText(log, ""); }
            File.SetLastWriteTimeUtc(log, DateTime.UtcNow);
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath(),
            };
            psi.ArgumentList.Add(Flag);
            StdHandles.KeepFromChildren();   // or Claude Code waits on the whole check for its line
            using var _ = Process.Start(psi);
        }
        catch { }
    }

    /// <summary>The <c>--self-update</c> run: one check, and the swap when a newer release passes. Its outcome goes to the log;
    /// it never throws.</summary>
    public static async Task<int> RunAsync()
    {
        if (Installed() is not { } exe) { return 0; }
        string dir = Path.GetDirectoryName(exe)!;
        // One check at a time: a lock file that goes when its handle closes, however this process ends.
        FileStream held;
        try { held = new FileStream(Path.Combine(dir, LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        using (held)
        {
            string fresh = Path.Combine(dir, NewName);
            string outcome;
            try { outcome = await UpdateAsync(exe, fresh); }
            catch (Exception ex) { outcome = $"failed: {ex.GetBaseException().Message}"; }
            TryDelete(fresh);
            Log(Path.Combine(dir, LogName), outcome);
        }
        return 0;
    }

    private static async Task<string> UpdateAsync(string exe, string fresh)
    {
        string old = exe + ".old";
        DeleteOld(exe);     // the exe the last update replaced, and any moved aside, once no render runs them
        TryDelete(fresh);   // what a check the watchdog ended left behind
        string? rid = RuntimeInformation.ProcessArchitecture switch { Architecture.X64 => "win-x64", Architecture.Arm64 => "win-arm64", _ => null };
        if (rid is null) { return $"no release exe for {RuntimeInformation.ProcessArchitecture}"; }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"claude-statusline/{Current}");
        // releases/latest redirects to the latest release's page, .../releases/tag/v1.0.<run>.
        const string TagPage = Repo + "/releases/tag/v";
        using var latest = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"{Repo}/releases/latest"));
        string page = latest.RequestMessage?.RequestUri?.AbsoluteUri ?? "";
        if (!latest.IsSuccessStatusCode || !page.StartsWith(TagPage, StringComparison.Ordinal)
            || !Version.TryParse(page[TagPage.Length..], out var offered))
        {
            return $"no latest release to read (HTTP {(int)latest.StatusCode}, {page})";
        }
        if (offered <= Current) { return $"{Current} is the latest"; }

        string tag = "v" + page[TagPage.Length..], asset = $"statusline-{rid}.exe";
        string sums = await http.GetStringAsync($"{Repo}/releases/download/{tag}/SHA256SUMS");
        // sha256sum's lines: the hash, then the name (a * before it in binary mode).
        string? want = sums.Split('\n')
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(f => f.Length == 2 && f[1].TrimStart('*') == asset)?[0];
        if (want is null) { return $"{tag}: its SHA256SUMS lists no {asset}"; }
        await using (var download = await http.GetStreamAsync($"{Repo}/releases/download/{tag}/{asset}"))
        await using (var file = File.Create(fresh))
        {
            await download.CopyToAsync(file);
        }
        if (!Sha256Of(fresh).Equals(want, StringComparison.OrdinalIgnoreCase)) { return $"{tag}: {asset} does not match its SHA256SUMS; kept {Current}"; }
        if (await DrawsALine(fresh) is { } why) { return $"{tag}: {why}; kept {Current}"; }

        string? aside = MoveOldAside(old);
        File.Move(exe, old);
        try { File.Move(fresh, exe); }
        catch
        {
            File.Move(old, exe);
            throw;
        }
        return $"updated {Current} to {offered}" + (aside is null ? "" : $" ({Path.GetFileName(old)} still ran, so it is {Path.GetFileName(aside)} now)");
    }

    /// <summary>Makes way for this exe to become <paramref name="old"/>: when the last update's exe is still there (a render that
    /// hung on it still runs it, so <see cref="DeleteOld"/> could not delete it), it is renamed to <c>statusline.exe.old.&lt;UTC
    /// time&gt;</c>, which Windows allows for a running exe, and that name is returned; else null. Until 2026-12-21 the swap waited
    /// for it instead, and two hung renders held every update back for two and a half days.</summary>
    internal static string? MoveOldAside(string old)
    {
        if (!File.Exists(old)) { return null; }
        string aside = $"{old}.{DateTime.UtcNow:yyyyMMddHHmmss}";
        File.Move(old, aside);
        return aside;
    }

    /// <summary>Deletes the last update's exe (<c>statusline.exe.old</c>) and those <see cref="MoveOldAside"/> renamed, each once
    /// no render runs it; one still running stays for the next check.</summary>
    internal static void DeleteOld(string exe)
    {
        if (Path.GetDirectoryName(exe) is not { } dir) { return; }
        string name = Path.GetFileName(exe) + ".old";
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, name + "*"))
            {
                string rest = Path.GetFileName(file)[name.Length..];
                if (rest.Length == 0 || rest[0] == '.') { TryDelete(file); }   // the .old and its .old.<time>, nothing else
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Has the downloaded exe draw a line from a sample payload, as the release workflow's smoke test does: null when it
    /// did, else what went wrong. A release that cannot run here is never swapped in. The payload names no folder, so the
    /// line starts no git.</summary>
    private static async Task<string?> DrawsALine(string exe)
    {
        const string Model = "self-update check";
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath(),
            };
            psi.Environment["COLUMNS"] = "300";
            using var cp = ContainedProcess.Start(psi, new ProcessLimits { DiesWithParent = true });
            var output = new StreamReader(cp.StandardOutput!, Encoding.UTF8).ReadToEndAsync();
            _ = new StreamReader(cp.StandardError!, Encoding.UTF8).ReadToEndAsync();
            using (var stdin = new StreamWriter(cp.StandardInput!, new UTF8Encoding(false)))
            {
                stdin.Write("{\"workspace\":{\"current_dir\":\"\"},\"model\":{\"display_name\":\"" + Model + "\"}}");
            }
            try
            {
                using var cts = new CancellationTokenSource(15_000);
                await cp.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { cp.Process.Kill(true); } catch { }
                return "the download did not finish drawing a line";
            }
            return (await output).Contains(Model, StringComparison.Ordinal) ? null : "the download drew no line";
        }
        catch (Exception ex) { return $"the download would not run: {ex.Message}"; }
    }

    private static string Sha256Of(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>Appends a check's outcome to the log, keeping its last 50 lines. Never throws.</summary>
    private static void Log(string path, string outcome)
    {
        try
        {
            var lines = File.Exists(path) ? File.ReadAllLines(path).Where(l => l.Length > 0).TakeLast(49).ToList() : [];
            lines.Add($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z {outcome}");
            File.WriteAllLines(path, lines);
        }
        catch { }
    }
}
