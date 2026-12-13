using Console.Lib;
using DIR.Lib;
using static Ansi;

public class UsageMeterTests
{
    [Theory]
    [InlineData(0.5, 10, 4, true)]    // 20 quarters, cell 4 starts at quarter 16: 4 quarters on it
    [InlineData(0.5, 10, 5, false)]   // cell 5 starts at quarter 20: none
    [InlineData(0.5, 10, 3, true)]
    [InlineData(0.0625, 10, 0, true)] // 2.5 quarters rounds up to 3: two or more on cell 0
    [InlineData(0.0625, 10, 1, false)]
    [InlineData(0.1875, 2, 0, true)]  // 1.5 quarters rounds up to 2: counts as fill
    [InlineData(0.125, 2, 0, false)]  // one quarter is not enough
    [InlineData(0.0, 10, 0, false)]
    [InlineData(1.0, 10, 9, true)]
    public void MarkerOnFill_AtQuarterBoundaries(double fraction, int cells, int cell, bool expected)
        => Assert.Equal(expected, UsageMeters.MarkerOnFill(fraction, cells, cell));

    [Fact]
    public void MergeSgrRuns_FoldsRepeatAfterText() => Assert.Equal($"{ESC}[31mabcd", UsageMeters.MergeSgrRuns($"{ESC}[31mab{ESC}[31mcd"));

    [Fact]
    public void MergeSgrRuns_FoldsRepeatAcrossAReset() => Assert.Equal($"{ESC}[31mabcd", UsageMeters.MergeSgrRuns($"{ESC}[31mab{ESC}[0m{ESC}[31mcd"));

    [Fact]
    public void MergeSgrRuns_FoldsAChainOfRepeats() => Assert.Equal($"{ESC}[31mabcdef", UsageMeters.MergeSgrRuns($"{ESC}[31mab{ESC}[31mcd{ESC}[31mef"));

    [Fact]
    public void MergeSgrRuns_KeepsDistinctEscapes()
    {
        string s = $"{ESC}[31mab{ESC}[32mcd";
        Assert.Equal(s, UsageMeters.MergeSgrRuns(s));
    }

    [Fact]
    public void UsageMeter_IsTenVisibleColumns()
        => Assert.Equal(10, LineWidth.VisibleWidth(UsageMeters.UsageMeter(23, null, "32", UsageMeters.UsageBarCells, TerminalPalette.Nominal)));

    [Fact]
    public void UsageMeter_WritesTheRoundedPercent()
        => Assert.Contains("24%", Strip(UsageMeters.UsageMeter(23.6, null, "32", 10, TerminalPalette.Nominal)));

    [Fact]
    public void UsageMeter_DrawsTheMarkerOnlyWithAPace()
    {
        Assert.DoesNotContain("┃", UsageMeters.UsageMeter(23, null, "32", 10, TerminalPalette.Nominal));
        Assert.Contains("┃", UsageMeters.UsageMeter(23, 0.7, "32", 10, TerminalPalette.Nominal));
    }

    [Fact]
    public void UsageMeter_AlarmColourIsTrueColour()
    {
        string bar = UsageMeters.UsageMeter(90, 0.5, HotPink, 10, TerminalPalette.Nominal);
        Assert.Contains("38;2;255;0;135", bar);
        Assert.DoesNotContain("38;2;255;0;135", UsageMeters.UsageMeter(90, 0.5, "31", 10, TerminalPalette.Nominal));
    }

    // The colours Windows Terminal's Campbell shows (the palette cannot be built in a test: TerminalPalette has no public
    // constructor), and the alarm's hot-pink, which is written in true colour and so shown as itself.
    private static readonly RGBAColor32 CampbellBlack = new(0x0C, 0x0C, 0x0C, 0xFF);

    [Theory]
    [InlineData(0xC5, 0x0F, 0x1F, true)]    // Campbell red: 3.2:1, under the label's 4.5:1, so the % and the ┃ go white
    [InlineData(0xC1, 0x9C, 0x00, false)]   // Campbell yellow: 7.5:1
    [InlineData(0x13, 0xA1, 0x0E, false)]   // Campbell green: 5.7:1
    [InlineData(0xFF, 0x00, 0x87, false)]   // hot-pink alarm: 5.2:1
    public void MarkerWhiteOnTrack_OnCampbellBlack(byte r, byte g, byte b, bool expected)
        => Assert.Equal(expected, UsageMeters.MarkerWhiteOnTrack(new RGBAColor32(r, g, b, 0xFF), CampbellBlack));

    [Fact]
    public void MarkerWhiteOnTrack_NotJudgedWithoutABackground()
        => Assert.False(UsageMeters.MarkerWhiteOnTrack(new RGBAColor32(0xC5, 0x0F, 0x1F, 0xFF), null));

    [Fact]
    public void UsageMeter_RedBarOnNominal_MarkerOnTheTrackKeepsTheBarsColour()
    {
        // 89 % fills nine cells; the pace's ┃ is on the tenth, the track. The nominal palette knows no background, so nothing changes.
        Assert.Equal("31", MarkerForeground(UsageMeters.UsageMeter(89, 0.95, "31", 10, TerminalPalette.Nominal)));
    }

    /// <summary>The foreground the ┃ is drawn in: the first SGR parameter of the last escape before it.</summary>
    private static string MarkerForeground(string bar)
    {
        int at = bar.IndexOf('┃');
        Assert.True(at >= 0, "no marker");
        var escapes = System.Text.RegularExpressions.Regex.Matches(bar[..at], "\x1b\\[([0-9;]*)m");
        return escapes.Count == 0 ? "" : escapes[^1].Groups[1].Value.Split(';')[0];
    }

    [Fact]
    public void UsageNumber_IsTheRoundedPercentInTheColour() => Assert.Equal(Color("33", "56%"), UsageMeters.UsageNumber(55.5, "33"));

    private static string Strip(string s) => System.Text.RegularExpressions.Regex.Replace(s, "\x1b\\[[0-9;]*m", "");
}
