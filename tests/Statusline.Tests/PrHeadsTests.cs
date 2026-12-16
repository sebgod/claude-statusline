using System.Text;

public class PrHeadsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly long NowTs = Now.ToUnixTimeSeconds();

    private static string At(int secondsAgo) => Now.AddSeconds(-secondsAgo).ToString("O");

    private static string File1(string heads, string? readAt = null, string repoKey = "SharpAstro/pilot", string version = "2")
        => "{\"version\":" + version + ",\"writtenAt\":\"" + At(0) + "\",\"node\":\"DE1\",\"repos\":{\"" + repoKey + "\":{\"readAt\":"
           + (readAt is null ? "\"" + At(5) + "\"" : readAt) + ",\"readBy\":\"DE1\",\"heads\":{" + heads + "}}}}";

    private static string Head(string branch, string checks, string number = "7", string state = "open")
        => "\"" + branch + "\":{\"number\":" + number + ",\"url\":\"https://github.com/SharpAstro/pilot/pull/7\",\"state\":\"" + state + "\",\"checks\":\"" + checks + "\",\"label\":\"x\"}";

    private static PrHeadAnswer Look(string json, string repo = "SharpAstro/pilot", string branch = "flight/x")
        => PrHeads.Lookup(json, repo, branch, Now);

    [Theory]
    [InlineData("passing", "pass")]
    [InlineData("pending", "pending")]
    [InlineData("failing", "fail")]
    [InlineData("none", "none")]
    [InlineData("whatever", "none")]
    public void Lookup_MapsChecks(string word, string expected)
    {
        var a = Look(File1(Head("flight/x", word)));
        Assert.Equal(PrHeadKind.Open, a.Kind);
        Assert.Equal(7, a.Number);
        Assert.Equal("https://github.com/SharpAstro/pilot/pull/7", a.Url);
        Assert.Equal(expected, a.Checks);
    }

    [Fact]
    public void Lookup_EmptyHeadsIsNoPr()
    {
        var a = Look(File1(""));
        Assert.Equal(PrHeadKind.NoPr, a.Kind);
        Assert.Equal(Now.AddSeconds(-5), a.ReadAt);
    }

    [Fact]
    public void Lookup_OtherBranchIsNoPr() => Assert.Equal(PrHeadKind.NoPr, Look(File1(Head("flight/y", "passing"))).Kind);

    [Fact]
    public void Lookup_MissingRepoIsUnknown() => Assert.Equal(PrHeadKind.Unknown, Look(File1(""), repo: "other/repo").Kind);

    [Fact]
    public void Lookup_RepoInOtherCaseIsFound() => Assert.Equal(PrHeadKind.Open, Look(File1(Head("flight/x", "passing"), repoKey: "sharpastro/PILOT")).Kind);

    [Fact]
    public void Lookup_BranchInOtherCaseIsNotFound() => Assert.Equal(PrHeadKind.NoPr, Look(File1(Head("Flight/X", "passing"))).Kind);

    [Fact]
    public void Lookup_FreshnessIsTheReadAtOfTheRepo()
    {
        Assert.Equal(PrHeadKind.Open, Look(File1(Head("flight/x", "passing"), "\"" + At(179) + "\"")).Kind);
        Assert.Equal(PrHeadKind.Unknown, Look(File1(Head("flight/x", "passing"), "\"" + At(181) + "\"")).Kind);
    }

    [Fact]
    public void Lookup_ReadAtFromAPeersClockAheadIsUnknown()
        => Assert.Equal(PrHeadKind.Unknown, Look(File1(Head("flight/x", "passing"), "\"" + At(-200) + "\"")).Kind);

    [Theory]
    [InlineData("\"not a date\"")]
    [InlineData("12")]
    [InlineData("null")]
    public void Lookup_BadReadAtIsUnknown(string readAt)
        => Assert.Equal(PrHeadKind.Unknown, Look(File1(Head("flight/x", "passing"), readAt)).Kind);

    [Theory]
    [InlineData("1")]
    [InlineData("3")]
    [InlineData("\"2\"")]
    [InlineData("2.5")]
    public void Lookup_OtherVersionIsUnknown(string version)
        => Assert.Equal(PrHeadKind.Unknown, Look(File1(Head("flight/x", "passing"), version: version)).Kind);

    [Fact]
    public void Lookup_MissingVersionIsUnknown()
        => Assert.Equal(PrHeadKind.Unknown, Look("{\"repos\":{\"SharpAstro/pilot\":{\"readAt\":\"" + At(1) + "\",\"heads\":{}}}}").Kind);

    [Fact]
    public void Lookup_MissingReposIsUnknown() => Assert.Equal(PrHeadKind.Unknown, Look("{\"version\":2}").Kind);

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("{\"version\":2,\"repos\":{\"SharpAstro/pi")]
    [InlineData("[1]")]
    public void Lookup_NotUsableJsonIsUnknown(string text) => Assert.Equal(PrHeadKind.Unknown, Look(text).Kind);

    [Theory]
    [InlineData("merged")]
    [InlineData("closed")]
    public void Lookup_MergedAndClosedAreDrawnFromTheFile(string state)
    {
        var kind = state == "merged" ? PrHeadKind.Merged : PrHeadKind.Closed;
        // closedAt is present and ignored; merged and closed heads carry no checks.
        var a = Look(File1("\"flight/x\":{\"number\":7,\"url\":\"u\",\"state\":\"" + state + "\",\"closedAt\":\"2026-12-10T02:40:39+00:00\"}"));
        Assert.Equal(kind, a.Kind);
        Assert.Equal(7, a.Number);
        Assert.Equal("u", a.Url);
    }

    [Theory]
    [InlineData("\"draft\"")]
    [InlineData("\"\"")]
    [InlineData("1")]
    public void Lookup_UnknownStateIsUnknownNeverOpen(string state)
        => Assert.Equal(PrHeadKind.Unknown, Look(File1("\"flight/x\":{\"number\":7,\"url\":\"u\",\"state\":" + state + ",\"checks\":\"passing\"}")).Kind);

    [Fact]
    public void Lookup_HeadWithoutStateIsUnknown()
        => Assert.Equal(PrHeadKind.Unknown, Look(File1("\"flight/x\":{\"number\":7,\"url\":\"u\",\"checks\":\"passing\"}")).Kind);

    [Fact]
    public void Read_MissingFileIsUnknownAndAWrittenFileIsRead()
    {
        string dir = Path.Combine(Path.GetTempPath(), "prheads-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "pr-heads.json");
            Assert.Equal(PrHeadKind.Unknown, PrHeads.Read(path, "SharpAstro/pilot", "flight/x", Now).Kind);
            File.WriteAllText(path, File1(Head("flight/x", "passing")));
            Assert.Equal(PrHeadKind.Open, PrHeads.Read(path, "SharpAstro/pilot", "flight/x", Now).Kind);
            Assert.Equal(PrHeadKind.Unknown, PrHeads.Read(dir, "SharpAstro/pilot", "flight/x", Now).Kind);   // a folder is unreadable
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Lookup_HeadWithoutNumberIsUnknown()
    {
        Assert.Equal(PrHeadKind.Unknown, Look(File1("\"flight/x\":{\"url\":\"u\",\"state\":\"open\",\"checks\":\"passing\"}")).Kind);
        Assert.Equal(PrHeadKind.Unknown, Look(File1(Head("flight/x", "passing", "\"7\""))).Kind);
    }

    [Theory]
    [InlineData("https://github.com/SharpAstro/pilot", "SharpAstro/pilot")]
    [InlineData("https://github.com/SharpAstro/pilot.git", "SharpAstro/pilot")]
    [InlineData("git@github.com:SharpAstro/pilot.git", "SharpAstro/pilot")]
    [InlineData("ssh://git@github.com/SharpAstro/pilot.git", "SharpAstro/pilot")]
    [InlineData("https://gitlab.com/a/b.git", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void RepoOf_ReadsGitHubOrigins(string? origin, string? expected) => Assert.Equal(expected, PrHeads.RepoOf(origin));

    [Fact]
    public void FilePath_OverrideWins() => Assert.Equal("C:\\x\\heads.json", PrHeads.FilePath("C:\\x\\heads.json"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void FilePath_EmptyOverrideUsesTheDataFolder(string? value)
        => Assert.Equal(PrHeads.FileName, Path.GetFileName(PrHeads.FilePath(value)));

    // ---- Decide ----

    private static (string branch, long? number, string? url, string state, string prState, long ts) Entry(
        string prState = "open", long ts = 0, long? number = 7, string state = "pass", string branch = "flight/x", string? url = "u")
        => (branch, number, url, state, prState, ts == 0 ? NowTs - 10 : ts);

    private static PrHeadAnswer Open(string checks = "pass", string? url = "u") => new(PrHeadKind.Open, 7, url, checks, Now.AddSeconds(-5));
    private static PrHeadAnswer NoPr() => new(PrHeadKind.NoPr, ReadAt: Now.AddSeconds(-5));

    [Fact]
    public void Decide_A_UnknownKeepsTodaysRule()
    {
        var u = PrHeadAnswer.Unknown;
        var fresh = Decide(u, Entry());
        Assert.Equal(Entry(), fresh.Draw); Assert.False(fresh.Refresh);
        var old = Decide(u, Entry(ts: NowTs - 90));
        Assert.Equal(Entry(ts: NowTs - 90), old.Draw); Assert.True(old.Refresh);
        var other = Decide(u, Entry(branch: "other"));
        Assert.Null(other.Draw); Assert.True(other.Refresh);
        var none = Decide(u, null);
        Assert.Null(none.Draw); Assert.True(none.Refresh);
        Assert.Null(none.Write);
    }

    [Fact]
    public void Decide_B_OpenDrawsTheFilesPrWithoutRefreshAndWritesOnChange()
    {
        var d = Decide(Open("fail"), Entry(state: "pass"));
        Assert.False(d.Refresh);
        Assert.Equal(("flight/x", (long?)7, "u", "fail", "open", NowTs), d.Draw);
        Assert.Equal(d.Draw, d.Write);
        Assert.NotNull(Decide(Open(), null).Write);
        Assert.NotNull(Decide(Open(), Entry(prState: "merged")).Write);
        Assert.NotNull(Decide(Open(), Entry(number: 8)).Write);
        Assert.NotNull(Decide(Open(url: "v"), Entry()).Write);
    }

    [Fact]
    public void Decide_B_OpenWritesNothingWhenTheCacheMatches()
    {
        var d = Decide(Open(), Entry());
        Assert.Null(d.Write);
        Assert.False(d.Refresh);
        Assert.NotNull(d.Draw);
    }

    [Theory]
    [InlineData("merged")]
    [InlineData("closed")]
    public void Decide_MergedOrClosedInTheFileIsDrawnWithoutRefreshAndCached(string prState)
    {
        var kind = prState == "merged" ? PrHeadKind.Merged : PrHeadKind.Closed;
        var a = new PrHeadAnswer(kind, 7, "u", ReadAt: Now.AddSeconds(-5));
        var d = Decide(a, null);
        Assert.False(d.Refresh);
        Assert.Equal(("flight/x", (long?)7, "u", "none", prState, NowTs), d.Draw);
        Assert.Equal(d.Draw, d.Write);
        Assert.NotNull(Decide(a, Entry()).Write);                 // the cache said open
        Assert.Null(Decide(a, Entry(prState: prState, state: "none")).Write);   // already what the file says
    }

    [Theory]
    [InlineData(",\"draft\":true", true)]
    [InlineData(",\"draft\":false", false)]
    [InlineData("", false)]                       // a file from a node that does not write draft yet
    [InlineData(",\"draft\":\"true\"", false)]    // only a JSON true is a draft
    public void Lookup_ReadsDraftOfAnOpenPrAndAbsentIsReady(string extra, bool draft)
    {
        var head = Head("flight/x", "passing").Replace("\"state\":\"open\"", "\"state\":\"open\"" + extra);
        var a = Look(File1(head));
        Assert.Equal(PrHeadKind.Open, a.Kind);
        Assert.Equal(draft, a.Draft);
    }

    [Fact]
    public void Decide_ADraftIsItsOwnPrStateAndKeepsItsChecks()
    {
        var a = Open("fail") with { Draft = true };
        var d = Decide(a, Entry(state: "fail"));
        Assert.Equal(("flight/x", (long?)7, "u", "fail", "draft", NowTs), d.Draw);
        Assert.Equal(d.Draw, d.Write);                                        // the cache said open: a draft is a change
        Assert.NotNull(Decide(Open("fail"), Entry(prState: "draft", state: "fail")).Write);   // marked ready for review
        Assert.Null(Decide(a, Entry(prState: "draft", state: "fail")).Write);    // already what the file says
    }

    [Fact]
    public void Decide_NoPrInAFreshReadDrawsNothingAndNeverRefreshes()
    {
        foreach (var c in new (string, long?, string?, string, string, long)?[] { null, Entry(branch: "other"), Entry(), Entry(ts: NowTs - 300), Entry(prState: "merged") })
        {
            var d = PrHeads.Decide(NoPr(), c, "flight/x", Now);
            Assert.Null(d.Draw); Assert.False(d.Refresh); Assert.Null(d.Write);
        }
    }

    [Fact]
    public void CacheJson_RoundTripsThroughParseCache()
    {
        var e = Entry(prState: "merged", ts: 1234);
        Assert.Equal(e, PrCache.ParseCache(Encoding.UTF8.GetString(PrCache.CacheJson(e))));
        var n = ("b", (long?)null, (string?)null, "none", "open", 9L);
        Assert.Equal(n, PrCache.ParseCache(Encoding.UTF8.GetString(PrCache.CacheJson(n))));
    }

    private static PrDecision Decide(PrHeadAnswer a, (string branch, long? number, string? url, string state, string prState, long ts)? c)
        => PrHeads.Decide(a, c, "flight/x", Now);
}
