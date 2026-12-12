using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public class PrCacheTests
{
    private static string Rollup(string json)
    {
        using var d = JsonDocument.Parse(json);
        return PrCache.Rollup(d.RootElement);
    }

    private static string Checks(params string[] items) => "{\"statusCheckRollup\":[" + string.Join(",", items) + "]}";
    private static string Run(string status, string? conclusion = null)
        => "{\"__typename\":\"CheckRun\",\"status\":\"" + status + "\"" + (conclusion is null ? "" : ",\"conclusion\":\"" + conclusion + "\"") + "}";
    private static string Ctx(string state) => "{\"__typename\":\"StatusContext\",\"state\":\"" + state + "\"}";

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"statusCheckRollup\":null}")]
    [InlineData("{\"statusCheckRollup\":[]}")]
    public void Rollup_NoneWithoutChecks(string json) => Assert.Equal("none", Rollup(json));

    [Fact]
    public void Rollup_PassWhenEveryCheckSucceeded()
        => Assert.Equal("pass", Rollup(Checks(Run("COMPLETED", "SUCCESS"), Run("COMPLETED", "SKIPPED"), Run("COMPLETED", "NEUTRAL"), Ctx("SUCCESS"))));

    [Theory]
    [InlineData("IN_PROGRESS")]
    [InlineData("QUEUED")]
    [InlineData("PENDING")]
    public void Rollup_PendingCheckRun(string status) => Assert.Equal("pending", Rollup(Checks(Run("COMPLETED", "SUCCESS"), Run(status))));

    [Theory]
    [InlineData("PENDING")]
    [InlineData("EXPECTED")]
    public void Rollup_PendingStatusContext(string state) => Assert.Equal("pending", Rollup(Checks(Ctx("SUCCESS"), Ctx(state))));

    [Theory]
    [InlineData("FAILURE")]
    [InlineData("TIMED_OUT")]
    [InlineData("STARTUP_FAILURE")]
    [InlineData("ACTION_REQUIRED")]
    [InlineData("CANCELLED")]
    public void Rollup_FailingConclusions(string conclusion) => Assert.Equal("fail", Rollup(Checks(Run("COMPLETED", "SUCCESS"), Run("COMPLETED", conclusion))));

    [Theory]
    [InlineData("FAILURE")]
    [InlineData("ERROR")]
    public void Rollup_FailingStatusContext(string state) => Assert.Equal("fail", Rollup(Checks(Ctx("SUCCESS"), Ctx(state))));

    [Fact]
    public void Rollup_FailBeatsPending() => Assert.Equal("fail", Rollup(Checks(Run("IN_PROGRESS"), Run("COMPLETED", "FAILURE"))));

    [Fact]
    public void ParseCache_FullEntry()
    {
        var c = PrCache.ParseCache("{\"branch\":\"flight/x\",\"number\":42,\"url\":\"https://github.com/o/r/pull/42\",\"state\":\"pass\",\"prState\":\"merged\",\"ts\":1893456000}");
        Assert.NotNull(c);
        Assert.Equal("flight/x", c.Value.branch);
        Assert.Equal(42L, c.Value.number);
        Assert.Equal("https://github.com/o/r/pull/42", c.Value.url);
        Assert.Equal("pass", c.Value.state);
        Assert.Equal("merged", c.Value.prState);
        Assert.Equal(1893456000L, c.Value.ts);
    }

    [Fact]
    public void ParseCache_NoPrStateReadsOpen() => Assert.Equal("open", PrCache.ParseCache("{\"branch\":\"b\",\"number\":1,\"state\":\"fail\",\"ts\":5}")!.Value.prState);

    [Fact]
    public void ParseCache_MissingFieldsAreDefaulted()
    {
        var c = PrCache.ParseCache("{}");
        Assert.NotNull(c);
        Assert.Equal("", c.Value.branch);
        Assert.Null(c.Value.number);
        Assert.Null(c.Value.url);
        Assert.Equal("none", c.Value.state);
        Assert.Equal("open", c.Value.prState);
        Assert.Equal(0L, c.Value.ts);
    }

    [Fact]
    public void ParseCache_NullNumberIsNoPr()
    {
        var c = PrCache.ParseCache("{\"branch\":\"b\",\"number\":null,\"state\":\"none\",\"prState\":\"open\",\"ts\":9}");
        Assert.NotNull(c);
        Assert.Null(c.Value.number);
        Assert.Equal(9L, c.Value.ts);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("{\"branch\":")]
    public void ParseCache_MalformedIsNull(string text) => Assert.Null(PrCache.ParseCache(text));

    [Fact]
    public void CachePath_NamesTheFileByPrefixAndTwelveHexOfSha1()
    {
        string hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes("https://github.com/o/r.git" + "\n" + "main")))[..12];
        string path = PrCache.CachePath("https://github.com/o/r.git", "main");
        Assert.Equal($"claude-sl-pr-{hash}.json", Path.GetFileName(path));
    }

    [Fact]
    public void CachePath_DiffersPerBranchAndPerRepo()
    {
        string a = PrCache.CachePath("https://github.com/o/r", "main");
        Assert.NotEqual(a, PrCache.CachePath("https://github.com/o/r", "flight/x"));
        Assert.NotEqual(a, PrCache.CachePath("https://github.com/o/other", "main"));
        Assert.Equal(a, PrCache.CachePath("https://github.com/o/r", "main"));
    }
}
