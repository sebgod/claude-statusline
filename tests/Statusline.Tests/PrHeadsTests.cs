using System.Text;

public class PrHeadsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly long NowTs = Now.ToUnixTimeSeconds();

    private static string At(int secondsAgo) => Now.AddSeconds(-secondsAgo).ToString("O");

    private static string File1(string heads, string? readAt = null, string repoKey = "SharpAstro/pilot", string version = "1")
        => "{\"version\":" + version + ",\"writtenAt\":\"" + At(0) + "\",\"node\":\"DE1\",\"repos\":{\"" + repoKey + "\":{\"readAt\":"
           + (readAt is null ? "\"" + At(5) + "\"" : readAt) + ",\"readBy\":\"DE1\",\"heads\":{" + heads + "}}}}";

    private static string Head(string branch, string checks, string number = "7")
        => "\"" + branch + "\":{\"number\":" + number + ",\"url\":\"https://github.com/SharpAstro/pilot/pull/7\",\"checks\":\"" + checks + "\",\"label\":\"x\"}";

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
    public void Lookup_EmptyHeadsIsNoOpenPr()
    {
        var a = Look(File1(""));
        Assert.Equal(PrHeadKind.NoOpenPr, a.Kind);
        Assert.Equal(Now.AddSeconds(-5), a.ReadAt);
    }

    [Fact]
    public void Lookup_OtherBranchIsNoOpenPr() => Assert.Equal(PrHeadKind.NoOpenPr, Look(File1(Head("flight/y", "passing"))).Kind);

    [Fact]
    public void Lookup_MissingRepoIsUnknown() => Assert.Equal(PrHeadKind.Unknown, Look(File1(""), repo: "other/repo").Kind);

    [Fact]
    public void Lookup_RepoInOtherCaseIsFound() => Assert.Equal(PrHeadKind.Open, Look(File1(Head("flight/x", "passing"), repoKey: "sharpastro/PILOT")).Kind);

    [Fact]
    public void Lookup_BranchInOtherCaseIsNotFound() => Assert.Equal(PrHeadKind.NoOpenPr, Look(File1(Head("Flight/X", "passing"))).Kind);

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
    [InlineData("2")]
    [InlineData("\"1\"")]
    [InlineData("1.5")]
    public void Lookup_OtherVersionIsUnknown(string version)
        => Assert.Equal(PrHeadKind.Unknown, Look(File1(Head("flight/x", "passing"), version: version)).Kind);

    [Fact]
    public void Lookup_MissingVersionIsUnknown()
        => Assert.Equal(PrHeadKind.Unknown, Look("{\"repos\":{\"SharpAstro/pilot\":{\"readAt\":\"" + At(1) + "\",\"heads\":{}}}}").Kind);

    [Fact]
    public void Lookup_MissingReposIsUnknown() => Assert.Equal(PrHeadKind.Unknown, Look("{\"version\":1}").Kind);

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("{\"version\":1,\"repos\":{\"SharpAstro/pi")]
    [InlineData("[1]")]
    public void Lookup_NotUsableJsonIsUnknown(string text) => Assert.Equal(PrHeadKind.Unknown, Look(text).Kind);

    [Fact]
    public void Lookup_HeadWithoutNumberIsUnknown()
    {
        Assert.Equal(PrHeadKind.Unknown, Look(File1("\"flight/x\":{\"url\":\"u\",\"checks\":\"passing\"}")).Kind);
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
    private static PrHeadAnswer NoOpen() => new(PrHeadKind.NoOpenPr, ReadAt: Now.AddSeconds(-5));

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

    [Fact]
    public void Decide_C_MergedOrClosedInTheCacheIsDrawnWithoutRefresh()
    {
        foreach (var s in new[] { "merged", "closed" })
        {
            var d = Decide(NoOpen(), Entry(prState: s));
            Assert.Equal(Entry(prState: s), d.Draw); Assert.False(d.Refresh); Assert.Null(d.Write);
        }
    }

    [Fact]
    public void Decide_D_OpenInTheCacheOlderThanTheReadRefreshesOnceAndDrawsTheCache()
    {
        var d = Decide(NoOpen(), Entry(ts: NowTs - 30));
        Assert.Equal(Entry(ts: NowTs - 30), d.Draw); Assert.True(d.Refresh); Assert.Null(d.Write);
    }

    [Fact]
    public void Decide_E_OpenInTheCacheSeenAfterTheReadIsDrawnWithoutRefresh()
    {
        foreach (long ts in new[] { NowTs - 5, NowTs - 2 })
        {
            var d = Decide(NoOpen(), Entry(ts: ts));
            Assert.Equal(Entry(ts: ts), d.Draw); Assert.False(d.Refresh); Assert.Null(d.Write);
        }
    }

    [Fact]
    public void Decide_F_NoOpenPrAndNothingForTheBranchDrawsNothing()
    {
        foreach (var c in new (string, long?, string?, string, string, long)?[] { null, Entry(branch: "other"), Entry(number: null) })
        {
            var d = PrHeads.Decide(NoOpen(), c, "flight/x", Now);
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
