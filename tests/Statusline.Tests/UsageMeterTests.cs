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

    [Fact]
    public void UsageMeter_RedBarOnNominal_MarkerOnTheTrackKeepsTheBarsColour()
    {
        // 89 % fills nine cells; the pace's ┃ is on the tenth, the track. The nominal palette knows no background: a ░ track.
        Assert.Equal("31", MarkerForeground(UsageMeters.UsageMeter(89, 0.95, "31", 10, TerminalPalette.Nominal)));
    }

    [Fact]
    public void UsageMeter_WithoutABackground_KeepsTheShadeTrack()
    {
        string bar = UsageMeters.UsageMeter(23, 0.7, "32", 10, TerminalPalette.Nominal);
        Assert.Contains("░", bar);
        Assert.DoesNotContain("48;2;", bar);
    }

    // Palettes that know their background, as Windows Terminal's settings give one. TerminalPalette has no public constructor,
    // and the one way in that takes colours, FromReplies (OSC 4/10/11 answers), is not public in Console.Lib 6.1, so it is reached
    // by reflection: the tests run on the JIT, the status line never does this.
    private static readonly TerminalPalette Campbell = FromReplies(
        ["0C0C0C", "C50F1F", "13A10E", "C19C00", "0037DA", "881798", "3A96DD", "CCCCCC",
         "767676", "E74856", "16C60C", "F9F1A5", "3B78FF", "B4009E", "61D6D6", "F2F2F2"], "CCCCCC", "0C0C0C");

    private static readonly TerminalPalette OneHalfLight = FromReplies(
        ["383A42", "E45649", "50A14F", "C18301", "0184BC", "A626A4", "0997B3", "FAFAFA",
         "4F525D", "DF6C75", "98C379", "E4C07A", "61AFEF", "C577DD", "56B5C1", "FFFFFF"], "383A42", "FAFAFA");

    private static readonly RGBAColor32 CampbellBlack = new(0x0C, 0x0C, 0x0C, 0xFF);
    private static readonly RGBAColor32 CampbellGreen = new(0x13, 0xA1, 0x0E, 0xFF);

    private static TerminalPalette FromReplies(string[] slots, string foreground, string background)
    {
        static string Spec(string hex) => $"rgb:{hex[..2]}/{hex[2..4]}/{hex[4..]}";
        var reply = new System.Text.StringBuilder();
        for (int i = 0; i < slots.Length; i++)
            reply.Append($"{ESC}]4;{i};{Spec(slots[i])}{ESC}\\");
        reply.Append($"{ESC}]10;{Spec(foreground)}{ESC}\\{ESC}]11;{Spec(background)}{ESC}\\");
        var fromReplies = typeof(TerminalPalette).GetMethod("FromReplies",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!;
        var palette = (TerminalPalette)fromReplies.Invoke(null, [reply.ToString(), null])!;
        Assert.NotNull(palette.Background);
        return palette;
    }

    [Fact]
    public void TrackTint_IsAThirdOfTheWayFromTheBackground()
    {
        var tint = UsageMeters.TrackTint(new RGBAColor32(0, 0, 0, 0xFF), new RGBAColor32(0xFF, 0x96, 0x00, 0xFF));
        Assert.InRange(tint.Red, 84, 86);
        Assert.InRange(tint.Green, 49, 51);
        Assert.Equal(0, tint.Blue);
    }

    [Fact]
    public void UsageMeter_WithABackground_TrackIsTheTintNotAShade()
    {
        string bar = UsageMeters.UsageMeter(7, 0.3, "32", 10, Campbell);
        var tint = UsageMeters.TrackTint(CampbellBlack, CampbellGreen);
        Assert.Contains($"48;2;{tint.Red};{tint.Green};{tint.Blue}", bar);
        Assert.DoesNotContain("░", bar);
        Assert.Contains("48;2;19;161;14", bar);   // the fill, in Campbell's own green in true colour: here the "7"'s cell
        Assert.Equal(10, LineWidth.VisibleWidth(bar));
        Assert.Contains("7%", Strip(bar));
    }

    [Fact]
    public void UsageMeter_WithADarkBackground_MarkerOnTheTrackIsWhite()
        // 7 % fills under one cell; the pace's ┃ is on the fourth, the track.
        => Assert.StartsWith("38;2;255;255;255", MarkerEscape(UsageMeters.UsageMeter(7, 0.3, "32", 10, Campbell)));

    [Fact]
    public void UsageMeter_WithALightBackground_MarkerOnTheTrackIsBlack()
        => Assert.StartsWith("38;2;0;0;0", MarkerEscape(UsageMeters.UsageMeter(7, 0.3, "32", 10, OneHalfLight)));

    [Fact]
    public void UsageMeter_WithABackground_AlarmIsHotPink()
        => Assert.Contains("38;2;255;0;135", UsageMeters.UsageMeter(90, 0.5, HotPink, 10, Campbell));

    /// <summary>The foreground the ┃ is drawn in: the first SGR parameter of the last escape before it.</summary>
    private static string MarkerForeground(string bar) => MarkerEscape(bar).Split(';')[0];

    /// <summary>The parameters of the last SGR escape before the ┃.</summary>
    private static string MarkerEscape(string bar)
    {
        int at = bar.IndexOf('┃');
        Assert.True(at >= 0, "no marker");
        var escapes = System.Text.RegularExpressions.Regex.Matches(bar[..at], "\x1b\\[([0-9;]*)m");
        return escapes.Count == 0 ? "" : escapes[^1].Groups[1].Value;
    }

    [Fact]
    public void UsageNumber_IsTheRoundedPercentInTheColour() => Assert.Equal(Color("33", "56%"), UsageMeters.UsageNumber(55.5, "33"));

    private static string Strip(string s) => System.Text.RegularExpressions.Regex.Replace(s, "\x1b\\[[0-9;]*m", "");
}
