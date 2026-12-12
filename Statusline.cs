using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Claude Code status line (NativeAOT). Two modes:
//   (default)      read the JSON payload on stdin, print the status line.
//   --refresh-pr   background mode: run `gh` for the branch's PR + CI rollup and
//                  write the cache file, then exit (spawned detached by the
//                  render path so the status line never blocks on the network).
//
// Icon vocabulary. These replaced the "Ctx:" / "Peak" / "Off-pk" / "5h:" / "7d:" /
// "rst:" / "~" / "(xhigh)" text labels — an icon costs the same width or less than the
// label it replaced but reads at a glance, and the line is dense enough that the words
// were the bulk of it. Colour still carries severity (green/yellow/red) independently:
//   💬  context window
//   🔥  in peak hours   💤  off-peak     ⏳  5-hour window   📅  7-day window
//   🌅  peak starts within the hour     🌇  peak ends within the hour
//   🔄  window resets at
//
// Meters are BLOCK CHARACTERS, not emoji, and that is deliberate: emoji are drawn from
// the emoji font's own palette and ignore ANSI SGR, so a 🔋 can never be tinted yellow.
// Anything whose severity must be readable as colour has to be text.
//   💬██20%░┃░░░  context window: the same bar, as wide, with its % always written (on the track when
//               the fill has no room), and its ┃ where auto-compact runs
//   ▁▃▅▇░  effort meter, low / medium / high / xhigh / max: the scale's bars up to the level, then
//          a ░ track cell per level not reached, all in the model's colour (low ▁░░░░, xhigh ▁▃▅▇░,
//          max ▁▃▅▇█), where the line has room; else one cell, its fill's height the level, on a
//          dark grey track (xhigh: ▇).
//          Max lights the scale in a brighter shade of the model's colour
//   ██▓░░┃░░░░  ⏳/📅 usage bar, drawn the way Claude's /usage draws it: the used share filled to a
//               quarter of a cell, a ░ track, and a ┃ where an even pace would be by now. Fill
//               past the ┃ means the window runs dry before it resets; the fill's colour says how
//               close (green comfortable, yellow only just makes it, red runs dry before reset).
//               The used % is always written: in the fill beside the icon where it has room, else on the track.
//   A line too wide for the terminal steps down before anything is cut: the effort meter to its one
//   cell, then 📅, ⏳ and 💬 each to its % alone in the bar's colour (📅38%), measuring after each step.
//
// One step past red: bold hot-pink (the Fable colour) is the ALARM tier. The ⏳ segment
// escalates to it when the window is projected dry within 15 minutes AND the reset is
// more than 15 minutes away — i.e. the reset will not arrive in time to rescue it.
//
// The path / branch / PR / model-name segments stay plain text: they are self-describing.

const char ESC = (char)27;   // ANSI/OSC escape
const string HotPink = "38;5;198;1";   // bold hot-pink: Fable's colour AND the alarm tier past red
const string HotPinkBright = "38;5;205;1";   // Fable's colour one step lighter: its effort bar at max
const string EffortScale = "▁▃▅▇█";   // the effort meter's bars: low, medium, high, xhigh, max
const string EffortTrack = "48;5;238";   // the one-cell effort form's background (#444444): its scale's empty part, visible on dark and light themes
const string Gray = "38;5;245";        // light gray: a watermark tier for metadata, not data
const long PrTtlSeconds = 90;   // how long a cached PR/checks result stays fresh
const long PrSpawnGuard = 15;   // min seconds between background refresh spawns
const int RefreshTimeoutMs = 30_000; // the longest a background refresh waits on gh before killing it
const int UsageBarCells = 10;   // every usage bar (💬, ⏳, 📅) is this wide, one size for all three: a cell is 10% and a quarter 2.5%, so it reads as a ruler
const int RenderBudgetMs = 10_000;   // the longest a render may live, whatever it waits on (stdin, git, a cold gh fetch)

// Hold no folder open. A process's working directory is a handle on that folder, and Claude Code starts this one in the
// session's folder: a run that hung (26 render processes were found alive after days, 2026-11-09) kept landed flights'
// worktrees from being removed ("held by holder unknown"). The folder is read once, then the process stands in TEMP.
var startDir = Directory.GetCurrentDirectory();
try { Directory.SetCurrentDirectory(Path.GetTempPath()); } catch { }

// And never outlive its job: a watchdog timer (no spinning) ends the process past its budget. A refresh's gh is in the
// kill-on-close job, so it ends with it.
var isRefresh = args.Length >= 4 && args[0] == "--refresh-pr";
using var watchdog = new System.Threading.Timer(_ => Environment.Exit(0), null, isRefresh ? RefreshTimeoutMs + 15_000 : RenderBudgetMs, Timeout.Infinite);

if (isRefresh)
{
    // Nothing waits on this process (the render that spawned it has long exited), so it must end on
    // its own and take its gh with it: a job that kills its members when its last handle closes ends
    // gh however this process goes, and the timeout bounds a gh that never answers. Without both,
    // a hung gh kept the two of them alive for days, holding the repo folder open.
    KillOnExitJob.Join();
    return await RefreshPr(repoDir: args[1], branch: args[2], cache: args[3], timeoutMs: RefreshTimeoutMs);
}

// ---------------- render mode ----------------

string raw;
using (var stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
{
    raw = stdin.ReadToEnd();
}
if (string.IsNullOrWhiteSpace(raw)) { return 0; }

JsonDocument doc;
try { doc = JsonDocument.Parse(raw); }
catch { return 0; }

using (doc)
{
    var root = doc.RootElement;
    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var segments = new List<string>();
    // Narrower forms a segment can give way to when the line has no room, tried in Step order at the end, once the
    // whole line can be measured, before the hard clip (see there).
    var giveWay = new List<(int Step, int At, string Narrow)>();
    const int StepEffort = 0, StepWeek = 1, StepFive = 2, StepContext = 3;

    // The status line is the only thing Claude Code hands rate_limits to: keep a copy for pilot's dashboard.
    CacheRateLimits(root, now);

    // --- cwd: "parent/base" (cyan), wrapped in an OSC 8 file:// link so clicking
    //     it opens the folder in Explorer. ---
    string cwd = Str(root, "workspace", "current_dir") ?? startDir;
    if (cwd.Length > 0)
    {
        string trimmed = cwd.TrimEnd('/', '\\');
        string baseName = Path.GetFileName(trimmed);
        string parentName = Path.GetFileName(Path.GetDirectoryName(trimmed) ?? "");
        string rel = parentName.Length > 0 ? $"{parentName}/{baseName}" : baseName;
        string colored = Color("36", rel);
        if (TryFolderUri(cwd, out string uri)) { colored = Osc8(uri, colored); }
        segments.Add(colored);
    }

    // --- git branch + posh-git-style dirty counts ---
    // ONE `git status --porcelain=v2 --branch` call yields the branch name,
    // ahead/behind, and every file's staged/unstaged state together — far fewer
    // process spawns than separate branch/rev-list/status calls (git spawns are
    // the status line's dominant cost). A null result means "not a git repo".
    string? branch = null;
    string? originUrl = null;
    string branchSeg = "";
    string? statusV2 = cwd.Length > 0 ? Git(cwd, "status", "--porcelain=v2", "--branch") : null;
    if (statusV2 is not null)
    {
        int ahead = 0, behind = 0;
        // ia/im/id = staged add/modify/delete, wm/wd = unstaged modify/delete,
        // ut = untracked, cf = conflicted (unmerged).
        int ia = 0, im = 0, id = 0, wm = 0, wd = 0, ut = 0, cf = 0;
        foreach (var line in statusV2.Split('\n'))
        {
            if (line.StartsWith("# branch.head "))
            {
                string h = line["# branch.head ".Length..].Trim();
                if (h.Length > 0 && h != "(detached)") { branch = h; }
            }
            else if (line.StartsWith("# branch.ab "))
            {
                foreach (var tok in line["# branch.ab ".Length..].Split(' '))
                {
                    if (tok.StartsWith('+')) { ahead = AsInt(tok[1..]); }
                    else if (tok.StartsWith('-')) { behind = AsInt(tok[1..]); }
                }
            }
            else if (line.Length >= 4 && (line[0] == '1' || line[0] == '2'))
            {
                char x = line[2], y = line[3];   // "1 XY …" — X staged, Y unstaged ('.' = unchanged)
                if (x == 'A' || x == 'C') { ia++; }
                else if (x == 'M' || x == 'R') { im++; }
                else if (x == 'D') { id++; }
                if (y == 'M' || y == 'A') { wm++; }
                else if (y == 'D') { wd++; }
            }
            else if (line.Length > 0 && line[0] == 'u') { cf++; }
            else if (line.Length > 0 && line[0] == '?') { ut++; }
        }

        if (branch is not null)
        {
            var suffix = new StringBuilder();
            if (ahead > 0) { suffix.Append($" ↑{ahead}"); }
            if (behind > 0) { suffix.Append($" ↓{behind}"); }

            string staged = "";
            if (ia > 0) { staged += $"+{ia}"; }
            if (im > 0) { staged += $"~{im}"; }
            if (id > 0) { staged += $"-{id}"; }
            if (staged.Length > 0) { suffix.Append(' ').Append(Color("32", $"●{staged}")); }

            string work = "";
            if (wm > 0) { work += $"~{wm}"; }
            if (wd > 0) { work += $"-{wd}"; }
            if (ut > 0) { work += $"?{ut}"; }
            if (work.Length > 0) { suffix.Append(' ').Append(Color("33", work)); }

            if (cf > 0) { suffix.Append(' ').Append(Color("31", $"!{cf}")); }

            bool dirty = (ia + im + id + wm + wd + ut + cf) > 0;
            string col = (ahead > 0 && behind > 0) ? "31" : dirty ? "33" : "32";
            // Repo origin → GitHub web base, used for the branch-name link and the
            // PR cache key (also the "has a remote" check). Replaces a separate
            // rev-parse --show-toplevel, so this adds no extra git spawn. The branch
            // NAME links to the GitHub branch page; the ahead/behind + dirty suffix
            // stays outside the link.
            originUrl = NullIfEmpty(Git(cwd, "config", "--get", "remote.origin.url"));
            string? ghBase = GitHubBase(originUrl);
            string branchText = Color(col, branch);
            if (ghBase is not null) { branchText = Osc8($"{ghBase}/tree/{branch}", branchText); }
            branchSeg = branchText + suffix.ToString();
        }
    }
    if (branchSeg.Length > 0) { segments.Add(branchSeg); }

    // --- GitHub PR for this branch (cached; refreshed in the background) ---
    // #<number> as an OSC 8 link to the PR, coloured by the CI rollup
    // (green=pass, yellow=pending, red=fail, grey=no checks).
    if (originUrl is not null && branch is not null)
    {
        // PR lookup is network-bound (~1-2s round-trip to api.github.com, variable),
        // so it NEVER blocks the render: show whatever's cached now and refresh in the
        // background when the entry is missing/stale. The number appears one repaint
        // after a branch is first seen — acceptable, since a synchronous fetch would
        // stall the prompt by that whole ~1-2s on every newly-seen branch.
        string cache = CachePath(originUrl);
        var cached = ReadCache(cache);
        bool needRefresh = cached is null || cached.Value.branch != branch
            || (now - cached.Value.ts) >= PrTtlSeconds;
        long lastSpawn = FileMtimeUnix(cache + ".at");
        if (needRefresh && (now - lastSpawn) >= PrSpawnGuard)
        {
            try { File.WriteAllText(cache + ".at", ""); } catch { }
            SpawnRefresh(cwd, branch, cache);
        }
        if (cached is { } c && c.branch == branch && c.number is long num)
        {
            string col = c.state switch { "pass" => "32", "pending" => "33", "fail" => "31", _ => "90" };
            string txt = Color(col, $"#{num}");
            if (c.url is not null) { txt = Osc8(c.url, txt); }
            segments.Add(txt);
        }
    }

    // --- model (magenta), with the current /effort level when the model reports one: a five-bar
    //     meter where the line has room, e.g. "Opus 5 ▁▃▅▇░" at xhigh
    //     (EffortMeter), else one cell on a track, "Opus 5 ▇" (EffortCell). Fable gets bright bold magenta instead, so the
    //     one model whose name doesn't say which tier it is announces itself. Blink
    //     (SGR 5) was tried first and CANNOT work here: Claude Code parses the status
    //     line's ANSI into its own attribute model and its compositor never re-emits
    //     the blink attribute to the terminal, under either TUI renderer. ---
    string? model = Str(root, "model", "display_name") ?? Str(root, "model", "id");
    if (!string.IsNullOrEmpty(model))
    {
        string? eff = Str(root, "effort", "level");
        bool fable = model.StartsWith("Fable", StringComparison.OrdinalIgnoreCase);
        string col = fable ? HotPink : "35";
        string label = Color(col, model);
        if (eff is not null)
        {
            // Max lights the whole scale AND in a brighter shade of the model's colour, so the top of it
            // stands out from xhigh by more than its last bar: the theme's bright magenta, or for Fable,
            // whose 198 is already at full brightness, its lighter tint 205 (#ff5faf).
            // Two forms: the five-bar meter where the line has room for it, else the one cell, the first
            // thing to give way.
            bool max = eff.Equals("max", StringComparison.OrdinalIgnoreCase);
            string lit = max ? (fable ? HotPinkBright : "95;1") : col;
            giveWay.Add((StepEffort, segments.Count, label + " " + EffortCell(eff, lit)));
            label += " " + EffortMeter(eff, lit);
        }
        segments.Add(label);
    }

    // --- context window usage: 💬, then the usage bar (as the ⏳/📅 windows draw it, as wide)
    //     with its % always written, e.g. 💬██20%░░░░░ — the absolute "used/size" it
    //     replaced (2026-12-12) is gone. Coloured by the absolute token count rather than the
    //     percentage — yellow past 200k, red past 600k (= 60% of a 1M window). Those are
    //     the zones where output quality degrades regardless of the nominal window size,
    //     so a raw % against a 1M window understates the risk. The bar shows the plain
    //     proportion; the COLOUR carries that risk weighting, which is why a 20%-full
    //     bar can already be amber. Falls back to the payload's own percentage when it
    //     doesn't carry the absolute fields (older Claude Code). ---
    //     Its ┃ is where auto-compact runs. The payload names no such point, so it comes from the settings
    //     (AutoCompactWindowSetting: modelSettings.<model>.autoCompactWindow, 600000 for Opus here) and is
    //     checked against the payload: its used_percentage is total_input_tokens against the auto-compact
    //     window, not context_window_size (code.claude.com docs/en/statusline, "Context window fields"), so
    //     the window in force is used × 100 / used_percentage (a 1M Opus on /autocompact auto reads 400K; it
    //     compacts at about 367K). That figure is read only from 10 % up, as the percentage may be a whole
    //     number and below that its rounding moves the window by more than half a cell. No ┃ when the window
    //     is the whole bar (auto-compact off, or as large as the context): the bar's end already says it.
    long? cwUsed = NumL(root, "context_window", "total_input_tokens");
    long? cwSize = NumL(root, "context_window", "context_window_size");
    if (cwUsed is long used && cwSize is long size && used > 0 && size > 0)
    {
        string col = used >= 600_000 ? "31" : used >= 200_000 ? "33" : "32";
        // The window this machine's settings name is exact, and taken while the payload's figure agrees with it
        // (within a tenth). Where they part, something the settings file does not show is in force (a project's
        // settings, the --autocompact flag), and the payload's figure is: put on the nearest 25k, the bar's
        // quarter-cell on 1M, so a whole-number percentage ticking up does not walk the ┃ across a cell's edge
        // (600K is one: 595K and 605K floor to different cells). CLAUDE_AUTOCOMPACT_PCT_OVERRIDE, the share of the
        // window it compacts at, moves the ┃ to that share.
        double? derived = Num(root, "context_window", "used_percentage") is double toCompact && toCompact >= 10
            ? Math.Round(used * 100.0 / toCompact / 25_000) * 25_000 : null;
        double? window = AutoCompactWindowSetting(Str(root, "model", "id")) is long set
            && (derived is not double seen || Math.Abs(seen - set) <= 0.1 * set) ? set : derived;
        double pctAt = int.TryParse(Environment.GetEnvironmentVariable("CLAUDE_AUTOCOMPACT_PCT_OVERRIDE"), out int pctOverride)
            && pctOverride is >= 1 and <= 100 ? pctOverride / 100.0 : 1.0;
        double? compactAt = window is double w && w * pctAt / size is double share && share < 0.95 ? share : null;
        giveWay.Add((StepContext, segments.Count, "💬" + UsageNumber(100.0 * used / size, col)));
        segments.Add("💬" + UsageBar(100.0 * used / size, compactAt, col, UsageBarCells));
    }
    else if (Num(root, "context_window", "used_percentage") is double pct)
    {
        string col = pct >= 80 ? "31" : pct >= 50 ? "33" : "32";
        giveWay.Add((StepContext, segments.Count, "💬" + UsageNumber(pct, col)));
        segments.Add("💬" + UsageBar(pct, null, col, UsageBarCells));
    }

    // --- Peak/off-peak indicator with countdown (🔥 peak / 💤 off-peak) ---
    // Peak = weekdays 13:00-19:00 UTC. During peak, 5h limits deplete faster;
    // the countdown shows time until the state flips.
    segments.Add(PeakSegment(now));

    // --- 5h + 7d rate windows with projection: a segment each, so each can give way on its own ---
    var (fiveRate, weekRate) = RateSegments(root, now);
    if (fiveRate is { } five) { giveWay.Add((StepFive, segments.Count, five.Narrow)); segments.Add(five.Full); }
    if (weekRate is { } week) { giveWay.Add((StepWeek, segments.Count, week.Narrow)); segments.Add(week.Full); }

    // --- $ spend (cyan) — only meaningful on pay-as-you-go (API) sessions. On a
    //     Claude.ai subscription (Pro/Max/Team) the estimate isn't real billing, and
    //     `rate_limits` is present in exactly that case — so its ABSENCE is the
    //     "show the dollar" signal. (No plan name is surfaced; the 5h/7d windows above
    //     already stand in for the subscription budget.) ---
    bool subscriber = root.TryGetProperty("rate_limits", out var rlObj) && rlObj.ValueKind == JsonValueKind.Object;
    if (!subscriber && Num(root, "cost", "total_cost_usd") is double usd && usd > 0)
    {
        segments.Add(Color("36", $"${usd:0.00}"));
    }

    // --- code churn this session: +added/-removed (green/red). ---
    long la = (long)(Num(root, "cost", "total_lines_added") ?? 0);
    long lr = (long)(Num(root, "cost", "total_lines_removed") ?? 0);
    if (la > 0 || lr > 0)
    {
        segments.Add($"{Color("32", $"+{la}")}/{Color("31", $"-{lr}")}");
    }

    // --- last-activity stamp (light gray), last on the line. Reads as a wall clock: at the
    //     moment of any repaint it IS the current time. What it actually holds is when this
    //     session last did something, so it stays frozen while you are away — which is the
    //     number you want on returning from lunch, to judge whether the 1-hour prompt cache is
    //     still warm (each turn refreshes that TTL, so "last turn + 1h" is the deadline).
    //
    //     Deliberately NOT DateTime.Now: that only reads as last-activity because the status
    //     line happens not to repaint while idle. Taking the transcript's last-write time makes
    //     it true by construction instead of by accident.
    //
    //     Being last means ClipToWidth eats it first on a narrow terminal — the accepted trade
    //     for keeping it clear of the segments you read constantly. ---
    segments.Add(Color(Gray, FmtTime(LastActivity(root, now), "HH:mm")));

    // Fit, then clip, on the FULLY BUILT line: the segments carry colour and hyperlinks, so width can
    // only be judged once they are joined. A 0 budget means "width unknown": every segment keeps its
    // full form and nothing is clipped.
    // While the line is too wide, segments give way to narrower forms one step at a time, measuring
    // after each: the effort meter to its one cell (4 columns back), then the 📅 bar to its coloured %,
    // then the ⏳ bar, then the 💬 bar (6 to 8 back each). A % keeps its bar's colour, so severity
    // survives; what goes is the ┃ (pace, auto-compact). 📅 before ⏳ because the week moves slowest.
    // Only a line still too wide after every step is clipped, from the right, with an ellipsis.
    int budget = ColumnBudget();
    string joined = string.Join(" | ", segments);
    if (budget > 0)
    {
        foreach (var (_, at, narrow) in giveWay.OrderBy(g => g.Step))
        {
            if (VisibleWidth(joined) <= budget) { break; }
            segments[at] = narrow;
            joined = string.Join(" | ", segments);
        }
    }
    string result = ClipToWidth(joined, budget);
    var bytes = Encoding.UTF8.GetBytes(result);
    using var so = Console.OpenStandardOutput();
    so.Write(bytes, 0, bytes.Length);
}
return 0;

// ===================== helpers =====================

/// <summary>Wrap text in an ANSI SGR colour then reset.</summary>
static string Color(string code, string text) => $"{ESC}[{code}m{text}{ESC}[0m";

/// <summary>OSC 8 hyperlink: ESC ]8;;URL ST  text  ESC ]8;; ST  (ST = ESC \).</summary>
static string Osc8(string url, string text) => $"{ESC}]8;;{url}{ESC}\\{text}{ESC}]8;;{ESC}\\";

/// <summary>A <c>file://</c> URI for a directory path (so an OSC 8 link opens it in Explorer);
/// false if the path can't be represented as one.</summary>
static bool TryFolderUri(string path, out string uri)
{
    uri = "";
    try { uri = new Uri(path).AbsoluteUri; return true; }
    catch { return false; }
}

/// <summary>Read a nested string property (<c>a.b</c>) from the payload, or null.</summary>
static string? Str(JsonElement root, string a, string b)
    => root.TryGetProperty(a, out var o) && o.ValueKind == JsonValueKind.Object
       && o.TryGetProperty(b, out var v) && v.ValueKind == JsonValueKind.String
        ? v.GetString() : null;

/// <summary>Unix seconds of the last activity in this session — the transcript's last-write time,
/// which advances on every turn and then holds still while the session is idle.
///
/// Falls back to <paramref name="now"/> when there is no readable transcript path: a repaint is
/// itself activity, so the current time is the honest answer rather than hiding the segment. That
/// fallback loses the while-you-were-away property, which is why the transcript is preferred.</summary>
static long LastActivity(JsonElement root, long now)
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
static double? Num(JsonElement root, string a, string b)
    => root.TryGetProperty(a, out var o) && o.ValueKind == JsonValueKind.Object
       && o.TryGetProperty(b, out var v) && v.ValueKind == JsonValueKind.Number
        ? v.GetDouble() : null;

/// <summary>Read a nested numeric property (<c>a.b</c>) as a long, or null.</summary>
static long? NumL(JsonElement root, string a, string b) => Num(root, a, b) is double d ? (long)d : null;

/// <summary>Read a Unix-seconds timestamp nested under <c>rate_limits.window.resets_at</c>
/// (numeric today; also tolerate an ISO-8601 string), or null.</summary>
static long? ResetAt(JsonElement root, string window)
{
    if (!root.TryGetProperty("rate_limits", out var rl) || rl.ValueKind != JsonValueKind.Object) { return null; }
    if (!rl.TryGetProperty(window, out var w) || w.ValueKind != JsonValueKind.Object) { return null; }
    if (!w.TryGetProperty("resets_at", out var v)) { return null; }
    if (v.ValueKind == JsonValueKind.Number) { return v.GetInt64(); }
    if (v.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(), out var dto)) { return dto.ToUnixTimeSeconds(); }
    return null;
}

/// <summary>Read the used-percentage of a rate-limit window, or null.</summary>
static double? UsedPct(JsonElement root, string window)
{
    if (!root.TryGetProperty("rate_limits", out var rl) || rl.ValueKind != JsonValueKind.Object) { return null; }
    if (!rl.TryGetProperty(window, out var w) || w.ValueKind != JsonValueKind.Object) { return null; }
    return w.TryGetProperty("used_percentage", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}

static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

/// <summary>Claude Code's config directory: <c>CLAUDE_CONFIG_DIR</c>, else <c>~/.claude</c>.</summary>
static string ConfigDir() => Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

/// <summary>The auto-compact window this machine sets for <paramref name="modelId"/>, in tokens, in Claude Code's order:
/// <c>CLAUDE_CODE_AUTO_COMPACT_WINDOW</c> (a count, or with k or M; raised to 100000 as Claude Code raises it), else the
/// user settings' <c>modelSettings.&lt;model&gt;.autoCompactWindow</c>, else their <c>autoCompactWindow</c>. Null for none,
/// for <c>"auto"</c> (the model's own window, which only the payload says) and when the file cannot be read. A
/// project's settings and the <c>--autocompact</c> flag are not read here; the payload's figure catches those.</summary>
static long? AutoCompactWindowSetting(string? modelId)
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
static long? TokenCount(string? text)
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
static void CacheRateLimits(JsonElement root, long now)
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

/// <summary>Column width of one rune. Emoji are double-width; the variation selector and ZWJ that
/// glue sequences together contribute nothing. The explicit BMP list is the Emoji_Presentation set
/// — codepoints below U+1F300 that still render wide, ⏳ (U+23F3) among them. Without it a BMP
/// emoji would be counted as one column and the clip would land a column late.</summary>
static int RuneWidth(Rune r)
{
    int v = r.Value;
    if (v is 0xFE0F or 0x200D) { return 0; }
    if (v >= 0x1F300) { return 2; }
    if (v is >= 0x23E9 and <= 0x23F3 or >= 0x2648 and <= 0x2653 or >= 0x26F2 and <= 0x26F3
        or >= 0x270A and <= 0x270B or >= 0x2753 and <= 0x2755 or >= 0x2795 and <= 0x2797
        or >= 0x2B1B and <= 0x2B1C) { return 2; }
    if (v is 0x231A or 0x231B or 0x25FD or 0x25FE or 0x2614 or 0x2615 or 0x267F or 0x2693
        or 0x26A1 or 0x26AA or 0x26AB or 0x26BD or 0x26BE or 0x26C4 or 0x26C5 or 0x26CE
        or 0x26D4 or 0x26EA or 0x26F5 or 0x26FA or 0x26FD or 0x2705 or 0x2728 or 0x274C
        or 0x274E or 0x2757 or 0x27B0 or 0x27BF or 0x2B50 or 0x2B55) { return 2; }
    return 1;
}

/// <summary>Walk a rendered line, counting only what the terminal actually prints: ANSI CSI (colour)
/// and OSC (hyperlink) sequences are skipped wholesale. Returns the visible column width. When
/// <paramref name="stopAt"/> is non-negative the walk stops as soon as the NEXT glyph would push past
/// it, reporting the index to cut at in <paramref name="cut"/> — always a rune boundary outside any
/// escape sequence, so a cut can sever neither a surrogate pair nor a control sequence.</summary>
static int Walk(string text, int stopAt, out int cut)
{
    int width = 0;
    cut = text.Length;
    for (int i = 0; i < text.Length;)
    {
        if (text[i] == ESC)
        {
            int j = i + 1;
            if (j < text.Length && text[j] == '[')
            {
                // CSI: parameter bytes, then a final byte in @-~.
                j++;
                while (j < text.Length && (text[j] < '@' || text[j] > '~')) { j++; }
                i = Math.Min(j + 1, text.Length);
            }
            else if (j < text.Length && text[j] == ']')
            {
                // OSC: runs to the ST terminator, ESC \ (two chars).
                j++;
                while (j < text.Length && text[j] != ESC) { j++; }
                i = Math.Min(j + 2, text.Length);
            }
            else { i = j; }
            continue;
        }
        if (!Rune.TryGetRuneAt(text, i, out Rune rune)) { i++; continue; }   // lone surrogate
        int w = RuneWidth(rune);
        if (stopAt >= 0 && width + w > stopAt) { cut = i; return width; }
        width += w;
        i += rune.Utf16SequenceLength;
    }
    return width;
}

/// <summary>Visible column width of a rendered line, escapes excluded.</summary>
static int VisibleWidth(string text) => Walk(text, -1, out _);

/// <summary>Hard-clip a fully built line to a column budget, appending an ellipsis so the truncation
/// is visible. One column is reserved for that ellipsis. The cut lands on a rune boundary outside any
/// escape sequence (see <see cref="Walk"/>), and BOTH an SGR reset and an OSC 8 hyperlink terminator
/// are appended: clipping inside a coloured run would otherwise bleed colour across the rest of the
/// row, and clipping inside a hyperlink's label would leave the link open so the remainder of the row
/// stayed clickable. Emitting either terminator when nothing is open is a harmless no-op.</summary>
static string ClipToWidth(string text, int budget)
{
    if (budget <= 2 || VisibleWidth(text) <= budget) { return text; }
    Walk(text, budget - 1, out int cut);
    return $"{text[..cut]}…{ESC}[0m{ESC}]8;;{ESC}\\";
}

/// <summary>The column budget for the finished line, or 0 when it can't be determined — in which case
/// nothing is clipped, i.e. exactly the old behaviour.
///
/// Claude Code's status-line payload carries no terminal width (checked against the 2.1.221 payload:
/// cwd/model/workspace/version/output_style/cost/context_window/exceeds_200k_tokens/fast_mode/effort/
/// thinking/rate_limits/vim/agent/remote/pr/worktree — no width anywhere), so the width is discovered
/// here instead: COLUMNS first as a deliberate override, then the inherited console via
/// <see cref="ConsoleGeometry.Width"/>. Note that <c>Console.WindowWidth</c> is NOT in that chain —
/// it queries the redirected stdout handle and throws for this process; CONOUT$ is what works.
///
/// One column is held back so a line exactly the width of the terminal cannot wrap.</summary>
static int ColumnBudget()
{
    if (int.TryParse(Environment.GetEnvironmentVariable("COLUMNS"), out int env) && env > 20) { return env - 1; }
    int console = ConsoleGeometry.Width();
    return console > 20 ? console - 1 : 0;
}

/// <summary>Three-state burn verdict for an exhaustion projection: the SGR colour it earns, and whether
/// the window runs dry first. Red when the projected burn empties the window BEFORE it resets, yellow
/// when the reset only just wins (headroom under a fifth of <paramref name="window"/>), green with
/// comfortable headroom. The usage bar's fill takes this colour (see <see cref="UsageBar"/>).</summary>
static (string col, bool runsOut) BurnGauge(long exhaust, long resetAt, long window)
{
    if (exhaust <= resetAt) { return ("31", true); }
    return exhaust - resetAt < window / 5 ? ("33", false) : ("32", false);
}

/// <summary>A usage bar's narrow form, for a line without room for <see cref="UsageBar"/>: the used share as a
/// whole number and %, rounded as the bar's own label is, in the bar's severity colour <paramref name="col"/>, so
/// green, yellow, red and the hot-pink alarm all survive the step down. The ┃ does not.</summary>
static string UsageNumber(double usedPct, string col) => Color(col, $"{(int)Math.Round(Math.Clamp(usedPct, 0, 100))}%");

/// <summary>A usage bar drawn the way Claude's /usage draws one: the used share as a fill rounded to a
/// quarter of a cell, so 33% of 10 cells is not off by up to a cell; the rest as a ░ track;
/// and a ┃ on its own cell where an even pace would be by now (<paramref name="pace"/>, 0 to 1; none
/// when null). Fill and track both take the severity colour <paramref name="col"/>, as the context
/// meter's █░░░ does; they differ by glyph, so the share never rests on colour alone. The ┃ says where
/// the pace is by its place: on the track it is in the bar's own colour, a solid stroke among the
/// dotted ░, so it belongs to the bar and is told from the line's | separators, which share the
/// terminal's foreground and which a ┃ in that foreground on the last cell read as part of (2026-12-12,
/// dark mode). Not bold: Windows Terminal draws a bold basic colour as its bright variant, and One Half
/// Light's bright green and yellow are too pale to see on white; on the fill (at least half a cell of it) it is in reverse video, a notch cut through the coloured cell, so the fill
/// keeps its colour under the marker and the notch reads in a dark and a light theme alike. It stays
/// inside the bar at 0 and at 1. Block characters, not emoji: emoji ignore ANSI SGR.
/// The cell where the fill ends is a shade, ▓ ▒ ░ for three, two and one quarter, not an eighth block
/// (▏▎▍▌▋▊▉) as /usage uses: an eighth block leaves the rest of its cell as bare terminal background,
/// which beside the dotted ░ track read as a black bar (2026-12-12). A shade fades into the track instead.</summary>
static string UsageBar(double usedPct, double? pace, string col, int cells)
{
    const string shades = " ░▒▓";   // index = quarters of a cell filled; 0 is never drawn
    int units = (int)Math.Clamp(Math.Round(usedPct / 100 * cells * 4), 0, cells * 4);
    int full = units / 4, part = units % 4;
    int mark = pace is double p ? (int)Math.Clamp(Math.Floor(p * cells), 0, cells - 1) : -1;
    bool markOnFill = mark < full || (mark == full && part >= 2);

    // The share as a number, on every bar (2026-12-12: at 9 cells full the bar alone could not say 90 % from 97 %, and
    // an empty bar said nothing). Written into the fill where its whole cells have room for it, beside the window's
    // icon, or just past the marker where the marker falls inside that span. Black on the fill colour: reverse video
    // with the fill as the foreground and pure black (256-colour 16, which no theme remaps and bold never brightens)
    // as the background. Measured: 5.6 to 8.0:1 on every fill in Campbell and One Half Light, but 3.5:1 on Campbell's
    // red, which no single colour fixes without knowing the theme (white is 6.1:1 there and 2.6:1 on yellow).
    // A label the fill has no room for goes on the track instead, in the fill's colour as the rest of the line's text
    // is, with one cell of ░ track between it and the fill (or a marker there), so it reads as sitting in the track:
    // a terminal cell holds one glyph, so a digit cannot be drawn over the ░ pattern itself, and a label pressed
    // against the fill or the ┃ read as a caption beside the bar (2026-12-12, "💬0%░░░░░░░░" and "⏳┃4%░░░░░░░"). It
    // is not drawn on the fill's colour as a fill label is: two coloured cells at 0 % would read as 20 % used. The
    // label never covers the marker.
    string label = $"{(int)Math.Round(Math.Clamp(usedPct, 0, 100))}%";
    int trackAt = full + (part > 0 ? 1 : 0);
    int labelAt = -1;
    bool labelOnFill = false;
    foreach (int from in new[] { 0, mark + 1 })
    {
        if (from >= 0 && from + label.Length <= full && (mark < from || mark >= from + label.Length)) { labelAt = from; labelOnFill = true; break; }
    }
    // On the track: the first place whose cell before is plain ░ (not the fill, its shaded edge or the marker). Where
    // none has room (two cells full and the marker on the 7th: 22 to 28 %), the first place clear of the marker
    // instead, touching what is before it: the number is worth more than the gap.
    for (int from = trackAt + 1; labelAt < 0 && from + label.Length <= cells; from++)
    {
        if (from - 1 != mark && (mark < from || mark >= from + label.Length)) { labelAt = from; }
    }
    for (int from = Math.Max(trackAt, 1); labelAt < 0 && from + label.Length <= cells; from++)
    {
        if (mark < from || mark >= from + label.Length) { labelAt = from; }
    }

    // Cells of one colour are run together, so the bar costs one escape per run, not per cell.
    var bar = new StringBuilder();
    var run = new StringBuilder();
    string? runCode = null;
    for (int i = 0; i < cells; i++)
    {
        var (glyph, code) = i == mark ? ('┃', markOnFill ? $"{col};7" : col)
            : labelAt >= 0 && i >= labelAt && i < labelAt + label.Length ? (label[i - labelAt], labelOnFill ? $"{col};48;5;16;7" : col)
            : i < full ? ('█', col)
            : i == full && part > 0 ? (shades[part], col)
            : ('░', col);
        if (code != runCode && run.Length > 0) { bar.Append(Color(runCode!, run.ToString())); run.Clear(); }
        runCode = code;
        run.Append(glyph);
    }
    if (run.Length > 0) { bar.Append(Color(runCode!, run.ToString())); }
    return bar.ToString();
}

/// <summary>An effort level's place on <see cref="EffortScale"/>: 1 for low up to 5 for max, 0 for a level it
/// does not know.</summary>
static int EffortRank(string level)
    => level.ToLowerInvariant() switch { "low" => 1, "medium" => 2, "high" => 3, "xhigh" => 4, "max" => 5, _ => 0 };

/// <summary>The effort level drawn as a five-cell meter on <see cref="EffortScale"/>: the bars up to the level,
/// then a ░ track cell for each level not reached, all in <paramref name="lit"/>, so low is ▁░░░░, xhigh ▁▃▅▇░
/// and max ▁▃▅▇█. The track is the usage bars' own: fill and track in one colour, told apart by the glyph, and
/// a ░ lights a fraction of its cell, so it reads dimmer than a bar on any theme. A fixed grey for the levels
/// not reached was tried first and measured as bright as the lit magenta on Campbell (1.13:1) and on One Half
/// Light (1.16:1), and no one grey is darker than the bars on a dark theme and lighter on a light one
/// (2026-12-12). The wide form, five columns: the line uses it when it has the room, and
/// <see cref="EffortCell"/> when it does not. An unrecognised level falls back to its own text in parens, so a
/// level added later renders as itself rather than vanishing.</summary>
static string EffortMeter(string level, string lit)
{
    int rank = EffortRank(level);
    return rank == 0 ? Color(lit, $"({level})") : Color(lit, EffortScale[..rank] + new string('░', EffortScale.Length - rank));
}

/// <summary>The effort level as one cell of <see cref="EffortScale"/>, its fill's height the level, drawn on
/// <see cref="EffortTrack"/> so the part above the fill is the scale's empty track rather than bare terminal
/// background: on black, the eighth ▇ leaves empty read as the gap between lines and xhigh looked like max
/// (2026-12-12). The narrow form, one column, for a line without room for <see cref="EffortMeter"/>.
/// Block characters rather than the 🐢🚶🏃🚀🛸 they replaced (2026-12-12): a block takes the model's colour
/// where an emoji keeps its own palette, and reads as a level without a legend. The same "(level)" fallback,
/// with no track.</summary>
static string EffortCell(string level, string lit)
{
    int rank = EffortRank(level);
    return rank == 0 ? Color(lit, $"({level})") : Color($"{lit};{EffortTrack}", EffortScale[rank - 1].ToString());
}

/// <summary>Parse an int defensively (git counts) — 0 on empty/non-numeric.</summary>
static int AsInt(string? s) => int.TryParse(s, out var n) ? n : 0;

/// <summary>Format a Unix timestamp as a LOCAL-time string (matches the bash <c>date -d @ts</c>).</summary>
static string FmtTime(long ts, string fmt)
    => DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime().ToString(fmt, CultureInfo.InvariantCulture);

/// <summary>Run <c>git --no-optional-locks -C cwd ...</c>; stdout trimmed, or null on failure.</summary>
static string? Git(string cwd, params string[] gitArgs)
{
    try
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--no-optional-locks");
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(cwd);
        foreach (var a in gitArgs) { psi.ArgumentList.Add(a); }
        using var p = Process.Start(psi);
        if (p is null) { return null; }
        string outp = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? outp.TrimEnd('\r', '\n') : null;
    }
    catch { return null; }
}

/// <summary>The peak/off-peak segment with a countdown to the next state flip.
/// Tri-state: 🔥 = in peak, 💤 = off-peak, and an amber in-between when the flip is
/// less than an hour out — 🌅 peak about to start, 🌇 peak about to end. The 1h
/// threshold matches the countdown's switch to bare minutes, so "shows minutes" and
/// "transitional colour" are the same state.</summary>
static string PeakSegment(long now)
{
    var utc = DateTime.UtcNow;
    var t13dt = new DateTime(utc.Year, utc.Month, utc.Day, 13, 0, 0, DateTimeKind.Utc);
    var t19dt = new DateTime(utc.Year, utc.Month, utc.Day, 19, 0, 0, DateTimeKind.Utc);
    long t13 = new DateTimeOffset(t13dt).ToUnixTimeSeconds();
    long t19 = new DateTimeOffset(t19dt).ToUnixTimeSeconds();

    int dow = (int)utc.DayOfWeek;          // Sun=0..Sat=6
    if (dow == 0) { dow = 7; }             // → Mon=1..Sun=7
    bool weekday = dow is >= 1 and <= 5;
    bool pkIn = weekday && now >= t13 && now < t19;

    long pkSecs;
    if (pkIn) { pkSecs = t19 - now; }
    else
    {
        long pkNext;
        if (weekday && now < t13) { pkNext = t13; }
        else
        {
            int add = dow switch { 5 => 3, 6 => 2, 7 => 1, _ => 1 };  // Fri/Sat/Sun→Mon, else tomorrow
            pkNext = new DateTimeOffset(t13dt.AddDays(add)).ToUnixTimeSeconds();
        }
        pkSecs = pkNext - now;
    }

    string cd = pkSecs < 3600 ? $"{pkSecs / 60}m"
        : pkSecs < 86400 ? $"{pkSecs / 3600}h{(pkSecs % 3600) / 60}m"
        : $"{pkSecs / 86400}d{(pkSecs % 86400) / 3600}h";
    bool near = pkSecs < 3600;
    return pkIn
        ? (near ? Color("33", $"🌇 {cd}") : Color("31", $"🔥 {cd}"))
        : (near ? Color("33", $"🌅 {cd}") : Color("32", $"💤 {cd}"));
}

// ---- Off-hours-aware exhaustion projection (7d window only) ----
// The naive projection assumed a constant 24/7 burn. In reality tokens are only spent during the working
// day (07:30-21:00 local); outside it ("off hours", 21:00-07:30) no usage is expected. So the burn rate
// is measured over the WORKING seconds elapsed so far, and the forward walk consumes only working
// seconds — skipping the nightly off hours. (Weekends are still counted as working days for now.)
//
// This ONLY makes sense for the multi-day 7d window. The short 5h window resets within a day (often the
// same evening), so skipping the overnight gap projects exhaustion PAST the reset — a nonsensical "you
// won't run out" reading. The 5h window uses the plain wall-clock projection below instead.

// Local hour-of-day (fractional) for a Unix timestamp — the projection lives in the user's local day.
static double LocalHour(long ts)
{
    var lt = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
    return lt.Hour + lt.Minute / 60.0 + lt.Second / 3600.0;
}

// Off hours = 21:00-07:30 local, when no token usage is expected; the rest is the working window.
static bool IsOffHours(long ts) { double h = LocalHour(ts); return h >= 21.0 || h < 7.5; }

// Unix time of <hour>:<minute> local on the same local day as ts.
static long LocalTimeOnDay(long ts, int hour, int minute)
{
    var lt = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
    return new DateTimeOffset(new DateTime(lt.Year, lt.Month, lt.Day, hour, minute, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
}

// 21:00 local on ts's day — the end of the working window ts sits in.
static long WorkEndTs(long ts) => LocalTimeOnDay(ts, 21, 0);

// The next 07:30 local strictly after ts (start of the next working day).
static long NextWorkStartTs(long ts)
{
    long today = LocalTimeOnDay(ts, 7, 30);
    if (today > ts) { return today; }
    var next = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime().AddDays(1);
    return new DateTimeOffset(new DateTime(next.Year, next.Month, next.Day, 7, 30, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
}

/// <summary>Working-hours seconds within [from, to] (nightly off hours subtracted).</summary>
static long WorkSecondsBetween(long from, long to)
{
    long total = 0, t = from;
    while (t < to)
    {
        if (IsOffHours(t)) { t = Math.Min(NextWorkStartTs(t), to); }
        else
        {
            long end = Math.Min(WorkEndTs(t), to);
            total += end - t;
            t = end;
        }
    }
    return total;
}

/// <summary>Walk <paramref name="need"/> working-hours seconds forward from <paramref name="from"/>,
/// skipping off hours; bounded by <paramref name="capTs"/> so a tiny burn rate can't loop unbounded.</summary>
static long AddWorkSeconds(long from, double need, long capTs)
{
    long t = from;
    while (need > 0 && t < capTs)
    {
        if (IsOffHours(t)) { t = NextWorkStartTs(t); continue; }
        long chunkEnd = WorkEndTs(t);
        long chunk = chunkEnd - t;
        if (chunk >= need) { return t + (long)Math.Round(need); }
        need -= chunk;
        t = chunkEnd;
    }
    return Math.Min(t, capTs);
}

/// <summary>Off-hours-aware exhaustion time: burn rate measured over working seconds elapsed since
/// <paramref name="start"/>, then projected forward over working seconds only. Returns 0 when no working
/// time has elapsed yet, so the caller shows no projection.</summary>
static long ProjectExhaustWorkHours(long start, long now, double usedPct, long capTs)
{
    long onElapsed = WorkSecondsBetween(start, now);
    if (onElapsed <= 0 || usedPct <= 0) { return 0; }
    double rate = usedPct / onElapsed;          // % per working second
    double need = (100 - usedPct) / rate;       // working seconds to spend the rest
    return AddWorkSeconds(now, need, capTs);
}

/// <summary>Naive constant-rate (24/7 wall-clock) exhaustion time: burn rate measured over the wall-clock
/// seconds elapsed since <paramref name="start"/>, projected forward at the same rate — no off-hours
/// skipping. This is the right model for the short 5h window, which resets within a day. Returns 0 when no
/// time has elapsed or nothing has been used, so the caller shows no projection.</summary>
static long ProjectExhaustLinear(long start, long now, double usedPct)
{
    long elapsed = now - start;
    if (elapsed <= 0 || usedPct <= 0) { return 0; }
    double rate = usedPct / elapsed;            // % per wall-clock second
    double need = (100 - usedPct) / rate;       // wall-clock seconds to spend the rest
    return now + (long)Math.Round(need);
}

/// <summary>The ⏳ (5h) and 📅 (7d) rate-limit segments, each null if the payload carries no data for its window.
/// Each comes in two forms. Full reads "&lt;window&gt;&lt;usage bar&gt; 🔄&lt;resets-at&gt;"; Narrow, for a line
/// without room for the bar, has the used % in the bar's colour in its place (<see cref="UsageNumber"/>) and keeps
/// the 🔄. In the full form the bar (see
/// <see cref="UsageBar"/>, which always writes the used %) stands in for the projected dry-at time it replaced. Its ┃ is
/// the even pace by the same model as the exhaustion projection that colours it (wall clock for 5h,
/// working hours for 7d), so fill past the ┃ and a red fill always agree.</summary>
static ((string Full, string Narrow)? Five, (string Full, string Narrow)? Week) RateSegments(JsonElement root, long now)
{
    (string Full, string Narrow)? fiveSeg = null, weekSeg = null;

    if (UsedPct(root, "five_hour") is double fiveWp)
    {
        int fiveW = (int)Math.Round(fiveWp);
        long? rst = ResetAt(root, "five_hour");
        double? pace = null;
        bool runsOut = false, tight = false, critical = false;
        if (rst is long r5)
        {
            pace = Math.Clamp((double)(now - (r5 - 5 * 3600)) / (5 * 3600), 0, 1);
            if (fiveW >= 10)
            {
                long exhaust = ProjectExhaustLinear(r5 - 5 * 3600, now, fiveWp);
                if (exhaust > now)
                {
                    var (gcol, ro) = BurnGauge(exhaust, r5, 5 * 3600);
                    runsOut = ro;
                    tight = gcol == "33";
                    // Dry within 15 minutes while the reset is still >15 minutes out: the reset
                    // won't rescue this session — escalate the whole segment past red to the alarm
                    // tier. (Reset within 15 minutes is NOT critical: relief arrives first.)
                    critical = exhaust <= now + 900 && r5 > now + 900;
                }
            }
        }
        // The fill takes the worse of the two pressure signals: how much is used, and how the burn projects.
        string col = critical ? HotPink : runsOut || fiveW >= 80 ? "31" : fiveW >= 50 || tight ? "33" : "32";
        // The reset only earns its width once the budget is under pressure — with a green bar there is
        // nothing to wait for. It appears as soon as EITHER the percentage or the burn projection leaves
        // green, so a high percentage still surfaces it even when the projection is suppressed (< 10%
        // used, or no reset in the payload).
        string reset = rst is long r5b && col != "32" ? " 🔄" + FmtTime(r5b, "HH:mm") : "";
        fiveSeg = ("⏳" + UsageBar(fiveWp, pace, col, UsageBarCells) + reset, "⏳" + UsageNumber(fiveWp, col) + reset);
    }

    if (UsedPct(root, "seven_day") is double weekWp)
    {
        int weekW = (int)Math.Round(weekWp);
        long? rst = ResetAt(root, "seven_day");
        double? pace = null;
        bool runsOut = false, tight = false;
        if (rst is long rw)
        {
            // Even pace in working hours, as the projection counts them: nights are not expected to burn.
            long start = rw - 7L * 24 * 3600;
            long total = WorkSecondsBetween(start, rw);
            if (total > 0) { pace = Math.Clamp((double)WorkSecondsBetween(start, Math.Min(now, rw)) / total, 0, 1); }
            if (weekW >= 10)
            {
                long exhaust = ProjectExhaustWorkHours(start, now, weekWp, now + 30L * 86400);
                if (exhaust > now)
                {
                    var (gcol, ro) = BurnGauge(exhaust, rw, 7L * 24 * 3600);
                    runsOut = ro;
                    tight = gcol == "33";
                }
            }
        }
        string col = runsOut || weekW >= 80 ? "31" : weekW >= 50 || tight ? "33" : "32";
        // Same rule as the 5h window above: hidden while comfortably green, shown the moment it matters.
        string reset = rst is long rwb && col != "32" ? " 🔄" + FmtTime(rwb, "ddd HH:mm") : "";
        weekSeg = ("📅" + UsageBar(weekWp, pace, col, UsageBarCells) + reset, "📅" + UsageNumber(weekWp, col) + reset);
    }

    return (fiveSeg, weekSeg);
}

/// <summary>Per-repo PR cache path (keyed by a short hash of the repo identity — the
/// remote origin URL).</summary>
static string CachePath(string repoKey)
{
    string hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(repoKey)))[..12];
    return Path.Combine(Path.GetTempPath(), $"claude-sl-pr-{hash}.json");
}

/// <summary>Map a git remote URL to its GitHub web base (<c>https://github.com/owner/repo</c>),
/// or null for a non-GitHub or unparseable remote. Handles the https, <c>git@</c> scp-like,
/// and <c>ssh://</c> forms and strips a trailing <c>.git</c>.</summary>
static string? GitHubBase(string? remote)
{
    if (string.IsNullOrEmpty(remote)) { return null; }
    string s = remote.Trim();
    string? path = null;
    foreach (var prefix in new[] { "git@github.com:", "https://github.com/", "ssh://git@github.com/" })
    {
        if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { path = s[prefix.Length..]; break; }
    }
    if (path is null) { return null; }
    if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) { path = path[..^4]; }
    path = path.TrimEnd('/');
    return path.Length > 0 ? $"https://github.com/{path}" : null;
}

/// <summary>Read the compact PR cache, or null if absent/unreadable.</summary>
static (string branch, long? number, string? url, string state, long ts)? ReadCache(string path)
{
    try
    {
        if (!File.Exists(path)) { return null; }
        using var d = JsonDocument.Parse(File.ReadAllText(path));
        var r = d.RootElement;
        string branch = r.TryGetProperty("branch", out var b) ? b.GetString() ?? "" : "";
        long? number = r.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt64() : null;
        string? url = r.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        string state = r.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? "none" : "none";
        long ts = r.TryGetProperty("ts", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt64() : 0;
        return (branch, number, url, state, ts);
    }
    catch { return null; }
}

/// <summary>A file's last-write time as Unix seconds, or 0 if it doesn't exist.</summary>
static long FileMtimeUnix(string path)
{
    try { return File.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero).ToUnixTimeSeconds() : 0; }
    catch { return 0; }
}

/// <summary>Spawn this exe detached in --refresh-pr mode (no window, non-blocking).</summary>
static void SpawnRefresh(string repoDir, string branch, string cache)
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
        Process.Start(psi);
    }
    catch { }
}

/// <summary>Background mode: query <c>gh</c> for the branch's PR + CI rollup and write the cache.</summary>
static async Task<int> RefreshPr(string repoDir, string branch, string cache, int timeoutMs = 0)
{
    long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    long? number = null;
    string? url = null;
    string state = "none";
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
        if (GitHubBase(Git(repoDir, "config", "--get", "remote.origin.url")) is { } web)
        {
            psi.Environment["GH_REPO"] = web["https://github.com/".Length..];
            psi.WorkingDirectory = Path.GetTempPath();
        }
        foreach (var a in new[] { "pr", "view", branch, "--json", "number,url,state,statusCheckRollup" })
        {
            psi.ArgumentList.Add(a);
        }
        using var p = Process.Start(psi);
        if (p is not null)
        {
            p.StandardInput.Close();
            // Read the pipes and await exit without blocking a thread. timeoutMs <= 0
            // waits indefinitely; a positive timeout cancels the wait and kills gh so a
            // slow/hung call can't hold up the inline cold-cache fetch (or keep the
            // detached --refresh-pr process alive) beyond ~timeoutMs.
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            bool completed = true;
            try
            {
                if (timeoutMs > 0)
                {
                    using var cts = new CancellationTokenSource(timeoutMs);
                    await p.WaitForExitAsync(cts.Token);
                }
                else
                {
                    await p.WaitForExitAsync();
                }
            }
            catch (OperationCanceledException)
            {
                completed = false;
                try { p.Kill(true); } catch { }
            }
            string outp = await outTask;
            await errTask;
            if (completed && p.ExitCode == 0 && outp.Length > 0)
            {
                using var d = JsonDocument.Parse(outp);
                var r = d.RootElement;
                if (r.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number)
                {
                    number = n.GetInt64();
                    url = r.TryGetProperty("url", out var u) ? u.GetString() : null;
                    state = Rollup(r);
                }
            }
        }
    }
    catch { }

    try
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("branch", branch);
            if (number is long num) { w.WriteNumber("number", num); } else { w.WriteNull("number"); }
            if (url is not null) { w.WriteString("url", url); }
            w.WriteString("state", state);
            w.WriteNumber("ts", ts);
            w.WriteEndObject();
        }
        string tmp = $"{cache}.{Environment.ProcessId}.tmp";
        File.WriteAllBytes(tmp, ms.ToArray());
        File.Move(tmp, cache, overwrite: true);
    }
    catch { }
    return 0;
}

/// <summary>Reduce a <c>gh</c> statusCheckRollup to pass / pending / fail / none.</summary>
static string Rollup(JsonElement r)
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

/// <summary>Puts this process in a Windows job that kills every member when its last handle closes. The
/// handle is this process's alone and is never closed by hand, so when the process ends, however it
/// ends (exit, crash, killed), Windows closes it and the children it started (gh) go with it. A child
/// joins the job by being started from a member, so call <see cref="Join"/> before starting any.
/// Best effort: off Windows, or where the job cannot be made, it does nothing.</summary>
internal static class KillOnExitJob
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION: the basic limits, the I/O counters, then four sizes.
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    public static void Join()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        try
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) { return; }
            var limits = new ExtendedLimits { LimitFlags = KillOnJobClose };
            if (SetInformationJobObject(job, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
            {
                AssignProcessToJobObject(job, GetCurrentProcess());
            }
            // The handle is deliberately left open: closing it is what kills the job.
        }
        catch { }
    }
}

/// <summary>Console geometry straight from Win32.
///
/// The status line always runs with its stdout redirected to a pipe — that is how Claude Code
/// collects the rendered line — so <c>Console.WindowWidth</c> throws: it asks for the screen-buffer
/// info of the STDOUT handle, and a pipe has none. The terminal size is still perfectly reachable
/// though, because the process INHERITS its parent terminal's console. <c>CONOUT$</c> is a special
/// filename that opens that inherited console's active screen buffer directly, bypassing the
/// redirected handle, and the window rectangle on it is the real column count.
///
/// This is why the invocation in settings.json needs no wrapper passing a width along: the value is
/// read at render time, so it also tracks live window resizes, which a value baked into the command
/// string could not.</summary>
internal static class ConsoleGeometry
{
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint ShareReadWrite = 0x00000003, OpenExisting = 3;

    // DllImport rather than the newer source-generated LibraryImport: the latter emits unsafe code
    // and so demands AllowUnsafeBlocks across the whole project, which is a lot of blast radius for
    // three calls. DllImport is resolved at compile time under NativeAOT just the same, and the
    // signatures here are blittable structs plus one UTF-16 string.
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleScreenBufferInfo(IntPtr handle, out ScreenBufferInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord { public short X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SmallRect { public short Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenBufferInfo
    {
        public Coord Size, CursorPosition;
        public ushort Attributes;
        public SmallRect Window;
        public Coord MaximumWindowSize;
    }

    /// <summary>Visible column count of the inherited console, or 0 when there is no console to ask
    /// (a headless/CI invocation, or stdin fed from a file) — 0 means "unknown", and the caller
    /// clips nothing rather than guessing a width.</summary>
    public static int Width()
    {
        IntPtr handle = CreateFile("CONOUT$", GenericRead | GenericWrite, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) { return 0; }
        try
        {
            return GetConsoleScreenBufferInfo(handle, out ScreenBufferInfo info)
                ? info.Window.Right - info.Window.Left + 1
                : 0;
        }
        finally { CloseHandle(handle); }
    }
}
