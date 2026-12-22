using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;
using static Ansi;
using static Payload;
using static LineWidth;
using static UsageMeters;
using static BurnProjection;
using static PeakHours;
using static Effort;
using static GitRepo;
using static PrCache;

// Claude Code status line (NativeAOT). Three modes:
//   (default)      read the JSON payload on stdin, print the status line.
//   --refresh-pr   background mode: run `gh` for the branch's PR + CI rollup and
//                  write the cache file, then exit (spawned detached by the
//                  render path so the status line never blocks on the network).
//                  The render asks pilot's pr-heads.json first (STATUSLINE_PR_HEADS
//                  replaces its path): a read of the repo under 3 minutes old answers
//                  with no gh: it says open (with checks, and whether a draft), merged or closed, and no
//                  entry means no PR. gh is only the fallback (no node, a stale read, a
//                  repo missing from the file, a version other than 2, a non-GitHub origin).
//   --self-update  background mode, release builds only: take a newer release's exe
//                  in place of this one (SelfUpdate.cs; spawned by a render at most
//                  once an hour).
//
// Icon vocabulary. These replaced the "Ctx:" / "Peak" / "Off-pk" / "5h:" / "7d:" /
// "rst:" / "~" / "(xhigh)" text labels — an icon costs the same width or less than the
// label it replaced but reads at a glance, and the line is dense enough that the words
// were the bulk of it. Colour still carries severity (green/yellow/red) independently:
//   💬  context window
//   🔥  in peak hours   💤  off-peak     ⏳  5-hour window   📅  7-day window
//   🌅  peak starts within the hour     🌇  peak ends within the hour
//   🔄  window resets at
//   🔀  the branch's PR is merged (its #number purple)   🚫  closed without merging (its #number grey)
//   📝  the branch's PR is a draft (its #number grey, whatever its checks say: a draft is not to be merged yet)
//
// Meters are BLOCK CHARACTERS, not emoji, and that is deliberate: emoji are drawn from
// the emoji font's own palette and ignore ANSI SGR, so a 🔋 can never be tinted yellow.
// Anything whose severity must be readable as colour has to be text.
//   💬20%█▊ ┃    context window: the same bar, as wide, with its % always written, and its ┃ where
//               auto-compact runs
//   ▁▃▅▇░  effort meter, low / medium / high / xhigh / max: the scale's bars up to the level, then
//          a ░ track cell per level not reached, all in the model's colour (low ▁░░░░, xhigh ▁▃▅▇░,
//          max ▁▃▅▇█), where the line has room; else one cell, its fill's height the level, on a
//          dark grey track (xhigh: ▇).
//          Max lights the scale in a brighter shade of the model's colour
//   ██▊  ┃      ⏳/📅 usage bar (Console.Lib's CellMeter): the used share as a fill, a track (the blanks), and a ┃
//               where an even pace would be by now. Fill past the ┃ means the window runs dry before it resets; the
//               fill's colour says how close (green comfortable, yellow only just makes it, red runs dry before reset).
//               The used % is always written, in white or black, 3:1 or better on the cell under it.
//               Where the tab's palette is known (Windows Terminal), the track is a background colour: the bar's
//               colour a third of the way from the terminal's background, a dim band on a dark theme and a pale wash
//               on a light one, with the fill's edge in eighths of a cell, as winget draws its progress bar. It is
//               all written in true colour, the palette's own colours, since a tint is none of the 16. The ┃ and
//               the % are in the palette's bright white (#F2F2F2 on Campbell, softer than pure white) or black,
//               whichever reads on the tint, the ┃ with the tint either side of it (a ░ track left it on a bare
//               cell, a dark gap each side); on the fill they keep that ink at 3:1, else take the other of white
//               and black (black on Campbell yellow, where it was a notch in the track's colour that read as a gap
//               in the fill). The % starts on the bar's first cell, so a small one crosses the
//               fill's edge: on Campbell white on both sides of it on green and red, black on a yellow fill. Where the
//               % or the ┃ sits on the fill's edge cell, that cell's background is the track mixed toward the fill by the eighths it
//               covers, so the edge moves through the % in eighths instead of jumping a whole cell at the half.
//   ██▓░░┃░░░░  Where the palette is not known (another terminal), no tint can be chosen for the theme: the track is
//               a ░ in the bar's colour on the terminal's own background, in the theme's 16 colours, the fill drawn to
//               a quarter of a cell (a half quarter rounds up: 1.25 % is one quarter), the ┃ white on the fill and the
//               bar's colour on the track, and the % on the fill where it has room, else on the track in the bar's
//               colour (on the fill, Campbell assumed: white on green and on red, black on yellow). The ⏳ alarm bar
//               is true-colour hot-pink either way and, like every CellMeter cell, not bold.
//   A line too wide for the terminal steps down before anything is cut: the effort meter to its one
//   cell, then 📅, ⏳ and 💬 each to its % alone in the bar's colour (📅38%), measuring after each step.
//
// One step past red: hot-pink (the Fable colour; bold outside the bars) is the ALARM tier. The ⏳ segment
// escalates to it when the window is projected dry within 15 minutes AND the reset is
// more than 15 minutes away — i.e. the reset will not arrive in time to rescue it.
//
// The path / branch / PR / model-name segments stay plain text: they are self-describing. The PR's one exception is
// the 🔀 or 🚫 of a PR that is no longer open, and the 📝 of a draft, since a #number alone cannot say it is done or not yet ready.


const int RenderBudgetMs = 10_000;   // the longest a render may live, whatever it waits on (stdin, git, a cold gh fetch)

// Hold no folder open. A process's working directory is a handle on that folder, and Claude Code starts this one in the
// session's folder: a run that hung (26 render processes were found alive after days, 2026-11-09) kept landed flights'
// worktrees from being removed ("held by holder unknown"). The folder is read once, then the process stands in TEMP.
var startDir = Directory.GetCurrentDirectory();
try { Directory.SetCurrentDirectory(Path.GetTempPath()); } catch { }

// And never outlive its job: a watchdog timer (no spinning) ends the process past its budget. A refresh's gh is started contained
// (Node.Lib), in a kill-on-close job of its own, so it ends with it.
var isRefresh = args.Length >= 4 && args[0] == "--refresh-pr";
var isSelfUpdate = args is [SelfUpdate.Flag];
using var watchdog = new System.Threading.Timer(_ => Environment.Exit(0), null,
    isRefresh ? RefreshTimeoutMs + 15_000 : isSelfUpdate ? SelfUpdate.BudgetMs : RenderBudgetMs, Timeout.Infinite);

if (isSelfUpdate)
{
    // The download's trial run is started contained, in a kill-on-close job of its own, so it ends with this process however it ends.
    return await SelfUpdate.RunAsync();
}

if (isRefresh)
{
    // Nothing waits on this process (the render that spawned it has long exited), so it must end on
    // its own and take its gh with it: gh is started contained, in a kill-on-close job of its own, which ends
    // gh however this process goes, and the timeout bounds a gh that never answers. Without both,
    // a hung gh kept the two of them alive for days, holding the repo folder open.
    return await RefreshPr(repoDir: args[1], branch: args[2], cache: args[3], timeoutMs: RefreshTimeoutMs);
}

// ---------------- render mode ----------------

string raw;
using (var stdin = new StreamReader(System.Console.OpenStandardInput(), Encoding.UTF8))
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
    string? commonGitDir = null;   // where the repo's config and remote refs live (see CommonGitDir)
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
            // PR cache key (also the "has a remote" check). Read from the repo's
            // config file, so it costs no git spawn (see OriginUrl). The branch
            // NAME links to the GitHub branch page; the ahead/behind + dirty suffix
            // stays outside the link.
            commonGitDir = CommonGitDir(cwd);
            originUrl = OriginUrl(cwd, commonGitDir);
            string? ghBase = GitHubBase(originUrl);
            string branchText = Color(col, branch);
            if (ghBase is not null) { branchText = Osc8($"{ghBase}/tree/{branch}", branchText); }
            branchSeg = branchText + suffix.ToString();
        }
    }
    if (branchSeg.Length > 0) { segments.Add(branchSeg); }

    // --- GitHub PR for this branch (from pilot's pr-heads.json when the node read the repo in the last 3 minutes,
    //     else cached and refreshed in the background by gh) ---
    // #<number> as an OSC 8 link to the PR. Open, it is coloured by the CI rollup
    // (green=pass, yellow=pending, red=fail, grey=no checks); merged, 🔀 and GitHub's purple;
    // closed without merging, 🚫 and grey; a draft, 📝 and grey (its checks do not colour it).
    // Not on the remote's default branch (origin/HEAD, see DefaultBranch): it has no PR of its own, and looking for one
    // started a gh every 90 s that found nothing.
    if (originUrl is not null && branch is not null && !(commonGitDir is not null && DefaultBranch(commonGitDir) == branch))
    {
        // PR lookup is network-bound (~1-2s round-trip to api.github.com, variable),
        // so it NEVER blocks the render: show whatever's cached now and refresh in the
        // background when the entry is missing/stale. The number appears one repaint
        // after a branch is first seen — acceptable, since a synchronous fetch would
        // stall the prompt by that whole ~1-2s on every newly-seen branch.
        // The node's pr-heads.json is asked first (PrHeads.cs): when it holds a fresh read of the repo, it answers without
        // gh (open, merged, closed, or no PR), and gh runs only as the fallback when the node has no fresh answer (PrHeads.Decide).
        // The file is read once, never waited for.
        string cache = CachePath(originUrl, branch);
        var cached = ReadCache(cache);
        var answer = PrHeads.RepoOf(originUrl) is { } headsRepo
            ? PrHeads.Read(PrHeads.FilePath(Environment.GetEnvironmentVariable(PrHeads.OverrideVariable)), headsRepo, branch, DateTimeOffset.FromUnixTimeSeconds(now))
            : PrHeadAnswer.Unknown;
        var decision = PrHeads.Decide(answer, cached, branch, DateTimeOffset.FromUnixTimeSeconds(now));
        if (decision.Write is { } toWrite) { WriteCache(cache, toWrite); }
        long lastSpawn = FileMtimeUnix(cache + ".at");
        if (decision.Refresh && (now - lastSpawn) >= PrSpawnGuard)
        {
            try { File.WriteAllText(cache + ".at", ""); } catch { }
            SpawnRefresh(cwd, branch, cache);
        }
        if (decision.Draw is { } c && c.branch == branch && c.number is long num)
        {
            // A PR that is no longer open says so ahead of its number, in its state's colour: its checks no longer
            // matter. The icon is inside the link, so it opens the PR too.
            string txt = c.prState switch
            {
                "merged" => "🔀" + Color(MergedPurple, $"#{num}"),
                "closed" => "🚫" + Color("90", $"#{num}"),
                "draft" => "📝" + Color("90", $"#{num}"),
                _ => Color(c.state switch { "pass" => "32", "pending" => "33", "fail" => "31", _ => "90" }, $"#{num}"),
            };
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
        segments.Add("💬" + UsageMeter(100.0 * used / size, compactAt, col, UsageBarCells, UsagePalette.Value.Value));
    }
    else if (Num(root, "context_window", "used_percentage") is double pct)
    {
        string col = pct >= 80 ? "31" : pct >= 50 ? "33" : "32";
        giveWay.Add((StepContext, segments.Count, "💬" + UsageNumber(pct, col)));
        segments.Add("💬" + UsageMeter(pct, null, col, UsageBarCells, UsagePalette.Value.Value));
    }

    // --- Peak/off-peak indicator with countdown (🔥 peak / 💤 off-peak) ---
    // Peak = weekdays 13:00-19:00 UTC. During peak, 5h limits deplete faster;
    // the countdown shows time until the state flips.
    segments.Add(PeakSegment(now));

    // --- 5h + 7d rate windows with projection: a segment each, so each can give way on its own ---
    var (fiveRate, weekRate) = RateSegments(root, now, TimeZoneInfo.Local, () => UsagePalette.Value.Value);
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
    segments.Add(Color(Gray, FmtTime(LastActivity(root, now), "HH:mm", TimeZoneInfo.Local)));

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
    using var so = System.Console.OpenStandardOutput();   // System. because Console.Lib brings a Console namespace
    so.Write(bytes, 0, bytes.Length);

    // A release build checks for a newer release at most once an hour, in the background (SelfUpdate.cs). Last, once the
    // line is out: when no check is due this is one file time; starting one costs a few milliseconds, once an hour.
    SelfUpdate.SpawnIfDue();
}
return 0;

