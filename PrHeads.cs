using System.Globalization;
using System.Text.Json;
using Node.Lib;
using static GitRepo;

/// <summary>What the node's pr-heads.json says about one branch: it does not know (Unknown), it has read the repo freshly and the
/// branch has no open PR (NoOpenPr), or it has the open PR (Open).</summary>
internal enum PrHeadKind { Unknown, NoOpenPr, Open }

/// <summary>The node's answer. <c>Number</c>, <c>Url</c> and <c>Checks</c> (in the cache's words: pass, pending, fail, none) are set
/// for Open; <c>ReadAt</c> for Open and NoOpenPr.</summary>
internal readonly record struct PrHeadAnswer(PrHeadKind Kind, long Number = 0, string? Url = null, string Checks = "none", DateTimeOffset ReadAt = default)
{
    internal static readonly PrHeadAnswer Unknown = new(PrHeadKind.Unknown);
}

/// <summary>What the PR segment does with the node's answer and the branch's cache: <c>Draw</c> is the entry to draw (null draws
/// nothing), <c>Refresh</c> whether to start --refresh-pr, <c>Write</c> the entry to put in the cache (null writes nothing).</summary>
internal readonly record struct PrDecision(
    (string branch, long? number, string? url, string state, string prState, long ts)? Draw,
    bool Refresh,
    (string branch, long? number, string? url, string state, string prState, long ts)? Write);

/// <summary>Pilot's pr-heads.json (SharpAstro/pilot#1809): the node's own read of every watched repo's open PRs, which the PR segment
/// prefers over calling gh. Version 1 is read here as pilot's src/README.md documents it; any other version is Unknown.</summary>
internal static class PrHeads
{
    // These repeat Pilot.Contracts, which is not a package.
    internal const string NodeFolder = "pilot2";
    internal const string NodeSocketVariable = "PILOT_NODE_SOCKET";

    /// <summary>A file path that replaces the node's file. For checks: on Windows the data folder is the system's local app data,
    /// which no environment variable moves, and the file there is the live node's.</summary>
    internal const string OverrideVariable = "STATUSLINE_PR_HEADS";
    internal const string FileName = "pr-heads.json";
    internal const int KnownVersion = 1;
    internal const long FreshSeconds = 180;   // how old (or ahead, for a peer's clock) a repo's readAt may be

    /// <summary>The file: the override when non-empty, else the node's data folder plus <see cref="FileName"/>. The value is a
    /// parameter so tests stay off process-wide environment variables.</summary>
    internal static string FilePath(string? overrideValue)
        => !string.IsNullOrEmpty(overrideValue)
            ? overrideValue
            : Path.Combine(new NodeSocketLocation(NodeFolder, NodeSocketVariable).DefaultDataFolder, FileName);

    /// <summary>owner/name of a GitHub origin, or null for any other.</summary>
    internal static string? RepoOf(string? originUrl)
        => GitHubBase(originUrl) is { } web ? web["https://github.com/".Length..] : null;

    /// <summary>Read the file once (no retry, no wait) and look the branch up. A missing or unreadable file is Unknown.</summary>
    internal static PrHeadAnswer Read(string path, string repo, string branch, DateTimeOffset now)
    {
        try { return File.Exists(path) ? Lookup(File.ReadAllText(path), repo, branch, now) : PrHeadAnswer.Unknown; }
        catch { return PrHeadAnswer.Unknown; }
    }

    /// <summary>The node's answer for one branch of one repo, from the file's text. Never throws.</summary>
    internal static PrHeadAnswer Lookup(string json, string repo, string branch, DateTimeOffset now)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var root = d.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { return PrHeadAnswer.Unknown; }
            if (!root.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number
                || !v.TryGetInt32(out int version) || version != KnownVersion) { return PrHeadAnswer.Unknown; }
            if (!root.TryGetProperty("repos", out var repos) || repos.ValueKind != JsonValueKind.Object) { return PrHeadAnswer.Unknown; }

            JsonElement entry = default;
            bool found = false;
            foreach (var p in repos.EnumerateObject())
            {
                if (string.Equals(p.Name, repo, StringComparison.OrdinalIgnoreCase)) { entry = p.Value; found = true; break; }
            }
            if (!found || entry.ValueKind != JsonValueKind.Object) { return PrHeadAnswer.Unknown; }

            // Freshness is the repo's readAt only, never the file's writtenAt or its modified time.
            if (!entry.TryGetProperty("readAt", out var ra) || ra.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(ra.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var readAt)) { return PrHeadAnswer.Unknown; }
            double age = (now - readAt).TotalSeconds;
            if (age > FreshSeconds || age < -FreshSeconds) { return PrHeadAnswer.Unknown; }

            if (!entry.TryGetProperty("heads", out var heads) || heads.ValueKind != JsonValueKind.Object) { return PrHeadAnswer.Unknown; }
            foreach (var h in heads.EnumerateObject())
            {
                if (!string.Equals(h.Name, branch, StringComparison.Ordinal)) { continue; }
                var head = h.Value;
                if (head.ValueKind != JsonValueKind.Object
                    || !head.TryGetProperty("number", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt64(out long number)) { return PrHeadAnswer.Unknown; }
                string? url = head.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                string checks = head.TryGetProperty("checks", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                string state = checks switch { "passing" => "pass", "pending" => "pending", "failing" => "fail", _ => "none" };
                return new PrHeadAnswer(PrHeadKind.Open, number, url, state, readAt);
            }
            return new PrHeadAnswer(PrHeadKind.NoOpenPr, ReadAt: readAt);
        }
        catch { return PrHeadAnswer.Unknown; }
    }

    /// <summary>The one rule: what to draw, whether to start a gh refresh, and what to write to the cache, from the node's answer and
    /// the branch's cache entry (as <see cref="PrCache.ParseCache"/> returns it).
    /// <para>The file holds open PRs only, so a PR that merged or closed is told apart from one that never existed by gh alone. The
    /// merged and closed state the line draws (#8) therefore costs one gh call when a PR leaves the file (rule d), and a lasting
    /// disagreement between the file and the cache costs at most one gh call per node read.</para></summary>
    internal static PrDecision Decide(PrHeadAnswer answer, (string branch, long? number, string? url, string state, string prState, long ts)? cached, string branch, DateTimeOffset now)
    {
        long nowTs = now.ToUnixTimeSeconds();
        bool mine = cached is { } m && m.branch == branch;

        switch (answer.Kind)
        {
            case PrHeadKind.Open:
            {
                var entry = (branch, (long?)answer.Number, answer.Url, answer.Checks, "open", nowTs);
                bool same = cached is { } c && c.branch == branch && c.number == answer.Number && c.url == answer.Url
                    && c.state == answer.Checks && c.prState == "open";
                return new PrDecision(entry, false, same ? null : entry);
            }

            case PrHeadKind.NoOpenPr:
                if (!mine || cached!.Value.number is null) { return new PrDecision(null, false, null); }   // (f)
                var cur = cached!.Value;
                if (cur.prState is "merged" or "closed") { return new PrDecision(cur, false, null); }      // (c)
                // (d) the PR left the file since the line last saw it open; (e) gh saw it after the node's read.
                return new PrDecision(cur, cur.ts < answer.ReadAt.ToUnixTimeSeconds(), null);

            default:   // (a) exactly the render's rule without the node
                bool refresh = cached is null || !mine || (nowTs - cached.Value.ts) >= PrCache.PrTtlSeconds;
                return new PrDecision(mine ? cached : null, refresh, null);
        }
    }
}
