public class GitConfigTests
{
    [Theory]
    [InlineData("https://github.com/sebgod/claude-statusline.git", "https://github.com/sebgod/claude-statusline")]
    [InlineData("https://github.com/sebgod/claude-statusline", "https://github.com/sebgod/claude-statusline")]
    [InlineData("https://github.com/sebgod/claude-statusline/", "https://github.com/sebgod/claude-statusline")]
    [InlineData("git@github.com:sebgod/claude-statusline.git", "https://github.com/sebgod/claude-statusline")]
    [InlineData("git@github.com:sebgod/claude-statusline", "https://github.com/sebgod/claude-statusline")]
    [InlineData("ssh://git@github.com/sebgod/claude-statusline.git", "https://github.com/sebgod/claude-statusline")]
    [InlineData("  https://github.com/o/r.git  ", "https://github.com/o/r")]
    public void GitHubBase_MapsGitHubRemotes(string remote, string expected) => Assert.Equal(expected, GitRepo.GitHubBase(remote));

    [Theory]
    [InlineData("https://gitlab.com/o/r.git")]
    [InlineData("git@bitbucket.org:o/r.git")]
    [InlineData("https://github.com/")]
    [InlineData("")]
    [InlineData(null)]
    public void GitHubBase_NullForOthers(string? remote) => Assert.Null(GitRepo.GitHubBase(remote));

    [Theory]
    [InlineData("https://x/y", "https://x/y")]
    [InlineData("  spaced  ", "spaced")]
    [InlineData("\"quoted value\"", "quoted value")]
    [InlineData("a \"b c\" d", "a b c d")]
    [InlineData("value # comment", "value")]
    [InlineData("value ; comment", "value")]
    [InlineData("\"has # inside\" # real comment", "has # inside")]
    [InlineData("\"has ; inside\"", "has ; inside")]
    [InlineData("a\\nb", "a\nb")]
    [InlineData("a\\tb", "a\tb")]
    [InlineData("a\\bb", "a\bb")]
    [InlineData("a\\\\b", "a\\b")]
    [InlineData("a\\\"b", "a\"b")]
    public void ConfigValue_ReadsAsGitDoes(string text, string expected) => Assert.Equal(expected, GitRepo.ConfigValue(text));

    [Fact]
    public void OriginUrl_FromTheRemoteOriginSection()
        => Assert.Equal("git@github.com:o/r.git", GitRepo.ParseOriginUrl(["[core]", "\tbare = false", "[remote \"origin\"]", "\turl = git@github.com:o/r.git", "\tfetch = +refs/heads/*:refs/remotes/origin/*"]));

    [Fact]
    public void OriginUrl_FromTheOldDottedSection()
        => Assert.Equal("https://x/y", GitRepo.ParseOriginUrl(["[remote.origin]", "url = https://x/y"]));

    [Theory]
    [InlineData("[REMOTE \"origin\"]")]   // the section name is case-insensitive
    [InlineData("[Remote.Origin]")]
    public void OriginUrl_SectionNameCaseIsIgnored(string header)
        => Assert.Equal("https://x/y", GitRepo.ParseOriginUrl([header, "URL = https://x/y"]));

    [Fact]
    public void OriginUrl_SubsectionCaseMatters()
        => Assert.Null(GitRepo.ParseOriginUrl(["[remote \"Origin\"]", "url = https://x/y"]));

    [Fact]
    public void OriginUrl_OtherRemotesAreIgnored()
        => Assert.Equal("https://x/origin", GitRepo.ParseOriginUrl(["[remote \"upstream\"]", "url = https://x/up", "[remote \"origin\"]", "url = https://x/origin"]));

    [Fact]
    public void OriginUrl_LastUrlWins()
        => Assert.Equal("https://x/second", GitRepo.ParseOriginUrl(["[remote \"origin\"]", "url = https://x/first", "url = https://x/second"]));

    [Fact]
    public void OriginUrl_PushUrlIsIgnored()
        => Assert.Equal("https://x/fetch", GitRepo.ParseOriginUrl(["[remote \"origin\"]", "url = https://x/fetch", "pushurl = https://x/push"]));

    [Fact]
    public void OriginUrl_OnlyPushUrlGivesNull()
        => Assert.Null(GitRepo.ParseOriginUrl(["[remote \"origin\"]", "pushurl = https://x/push"]));

    [Fact]
    public void OriginUrl_TrailingCommentIsTakenOff()
        => Assert.Equal("https://x/y", GitRepo.ParseOriginUrl(["[remote \"origin\"]", "url = https://x/y # mirror"]));

    [Fact]
    public void OriginUrl_NoRemoteGivesNull() => Assert.Null(GitRepo.ParseOriginUrl(["[core]", "bare = false"]));

    [Theory]
    [InlineData("ref: refs/remotes/origin/main", "main")]
    [InlineData("ref: refs/remotes/origin/main\n", "main")]
    [InlineData("ref: refs/remotes/origin/release/1.0\r\n", "release/1.0")]
    [InlineData("ref: refs/remotes/origin/", null)]
    [InlineData("ref: refs/remotes/upstream/main", null)]
    [InlineData("0123456789abcdef0123456789abcdef01234567", null)]
    [InlineData("", null)]
    public void DefaultBranch_FromTheOriginHeadText(string text, string? expected) => Assert.Equal(expected, GitRepo.ParseDefaultBranch(text));
}
