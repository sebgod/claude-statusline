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
    // and the one way in that takes colours, FromReplies (OSC 4/10/11 answers), is still internal in Console.Lib 7.1, so it is reached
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
        Assert.Equal(10, LineWidth.VisibleWidth(bar));
        Assert.Contains("7%", Strip(bar));
        // 7 % is six eighths of a cell: the "7" sits on the edge cell, shaded six eighths of the way from the track to the fill (Console.Lib 7.1).
        Assert.Equal(Bg(RGBAColor32.Mix(tint, CampbellGreen, 6 / 8f)), Cells(bar)[0].Bg);
    }

    /// <summary>One visible cell of a bar: its character and the true-colour foreground and background in force when it is drawn.</summary>
    private readonly record struct Cell(char Ch, string Fg, string Bg);

    private static string Bg(RGBAColor32 c) => $"{c.Red};{c.Green};{c.Blue}";

    private static RGBAColor32 Rgb(string triple)
    {
        var p = triple.Split(';').Select(byte.Parse).ToArray();
        return new RGBAColor32(p[0], p[1], p[2], 0xFF);
    }

    private static List<Cell> Cells(string bar)
    {
        var cells = new List<Cell>();
        string fg = "", bg = "";
        var rx = new System.Text.RegularExpressions.Regex("\x1b\\[([0-9;]*)m");
        int pos = 0;
        void Text(string s) { foreach (char ch in s) cells.Add(new Cell(ch, fg, bg)); }
        foreach (System.Text.RegularExpressions.Match m in rx.Matches(bar))
        {
            Text(bar[pos..m.Index]);
            pos = m.Index + m.Length;
            var p = m.Groups[1].Value.Split(';');
            if (m.Groups[1].Value is "" or "0") { fg = ""; bg = ""; continue; }
            for (int i = 0; i < p.Length; i++)
            {
                if (p[i] is "38" or "48" && i + 4 < p.Length && p[i + 1] == "2")
                {
                    string rgb = $"{p[i + 2]};{p[i + 3]};{p[i + 4]}";
                    if (p[i] == "38") fg = rgb; else bg = rgb;
                    i += 4;
                }
            }
        }
        Text(bar[pos..]);
        return cells;
    }

    public static TheoryData<string, double, int> EdgeCells => new()
    {
        { "Campbell", 12, 1 },
        { "Campbell", 22, 2 },
        { "OneHalfLight", 12, 1 },
        { "OneHalfLight", 22, 2 },
    };

    [Theory]
    [MemberData(nameof(EdgeCells))]
    public void UsageMeter_EdgeCellUnderThePercent_IsTheTrackMixedTowardTheFillByTheEighthsCovered(string scheme, double percent, int edge)
    {
        // 12 %: eighths 10, whole 1, rest 2, the "2" on the edge. 22 %: eighths 18, whole 2, rest 2, the "%" on the edge.
        bool dark = scheme == "Campbell";
        var palette = dark ? Campbell : OneHalfLight;
        var background = dark ? CampbellBlack : new RGBAColor32(0xFA, 0xFA, 0xFA, 0xFF);
        var green = dark ? CampbellGreen : new RGBAColor32(0x50, 0xA1, 0x4F, 0xFF);
        var track = UsageMeters.TrackTint(background, green);
        var cells = Cells(UsageMeters.UsageMeter(percent, null, "32", 10, palette));
        Assert.Equal(10, cells.Count);

        var mixed = RGBAColor32.Mix(track, green, 2 / 8f);
        Assert.Equal(Bg(mixed), cells[edge].Bg);
        Assert.True(RGBAColor32.ContrastRatio(Rgb(cells[edge].Fg), mixed) >= 3.0, $"ink {cells[edge].Fg} on {Bg(mixed)}");
        // Off the edge: the plain fill under the whole cells, the plain track after.
        for (int i = 0; i < edge; i++) Assert.Equal(Bg(green), cells[i].Bg);
        for (int i = edge + 1; i < 10; i++)
            if (cells[i].Ch == ' ') Assert.Equal(Bg(track), cells[i].Bg);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UsageMeter_MarkerOnTheEdgeCell_HasTheMixUnderItAndInkAt3To1(bool dark)
    {
        // 45 % with pace 0.47: eighths 36, whole 4, rest 4, and the pace's cell is the fifth (index 4), the edge.
        var palette = dark ? Campbell : OneHalfLight;
        var background = dark ? CampbellBlack : new RGBAColor32(0xFA, 0xFA, 0xFA, 0xFF);
        var green = dark ? CampbellGreen : new RGBAColor32(0x50, 0xA1, 0x4F, 0xFF);
        var track = UsageMeters.TrackTint(background, green);
        var cells = Cells(UsageMeters.UsageMeter(45, 0.47, "32", 10, palette));
        Assert.Equal('┃', cells[4].Ch);
        var mixed = RGBAColor32.Mix(track, green, 4 / 8f);
        Assert.Equal(Bg(mixed), cells[4].Bg);
        Assert.True(RGBAColor32.ContrastRatio(Rgb(cells[4].Fg), mixed) >= 3.0, $"ink {cells[4].Fg} on {Bg(mixed)}");
    }

    /// <summary>Campbell's bright white, the ink of the ┃ and the % there.</summary>
    private static readonly RGBAColor32 CampbellInk = new(0xF2, 0xF2, 0xF2, 0xFF);
    private static readonly RGBAColor32 CampbellYellow = new(0xC1, 0x9C, 0x00, 0xFF);

    [Fact]
    public void UsageMeter_MarkerOnAWholeYellowCell_IsBlackNotANotchInTheTracksColour()
    {
        // 40 % with pace 0.28: eighths 32, whole 4, and the pace's cell (index 2) is a whole cell of the fill. White has 2.3:1
        // on Campbell yellow; CellMeter's own fallback would be the track's colour, a notch that reads as a gap in the fill.
        var cells = Cells(UsageMeters.UsageMeter(40, 0.28, "33", 10, Campbell));
        Assert.Equal('┃', cells[2].Ch);
        Assert.Equal(Bg(CampbellYellow), cells[2].Bg);
        Assert.Equal(Bg(RGBAColor32.Black), cells[2].Fg);
    }

    [Fact]
    public void UsageMeter_MarkerOnAWholeGreenCell_StaysWhite()
        // Campbell's bright white has 3.06:1 on its green, over the 3:1 the ink needs, so it keeps the track's choice.
        => Assert.Equal(Bg(CampbellInk), Cells(UsageMeters.UsageMeter(40, 0.28, "32", 10, Campbell))[2].Fg);

    [Fact]
    public void UsageMeter_MarkerOnTheYellowEdgeCell_IsWhiteOnTheMix()
    {
        // 25 % with pace 0.28 (the 2026-12-21 screenshot): eighths 20, whole 2, rest 4, and the pace's cell is the edge. There
        // CellMeter mixes the track half way toward the fill and white keeps 4.5:1 on it.
        var track = UsageMeters.TrackTint(CampbellBlack, CampbellYellow);
        var cells = Cells(UsageMeters.UsageMeter(25, 0.28, "33", 10, Campbell));
        Assert.Equal('┃', cells[2].Ch);
        Assert.Equal(Bg(RGBAColor32.Mix(track, CampbellYellow, 4 / 8f)), cells[2].Bg);
        Assert.Equal(Bg(CampbellInk), cells[2].Fg);
    }

    [Theory]
    [InlineData("32", 7)]    // the 7 on the edge cell, six eighths covered, the % on the track (the 2026-12-23 screenshot)
    [InlineData("32", 9)]    // seven eighths
    [InlineData("32", 10)]   // the 1 on a whole cell, the rest on the track
    [InlineData("32", 40)]   // all of it on whole cells
    [InlineData("31", 7)]
    [InlineData("31", 70)]
    [InlineData(HotPink, 9)]
    [InlineData(HotPink, 90)]
    public void UsageMeter_PercentOnADarkBackground_IsInOneInkAcrossTheFillsEdge(string col, double percent)
    {
        var label = Cells(UsageMeters.UsageMeter(percent, null, col, 10, Campbell)).Where(c => char.IsAsciiDigit(c.Ch) || c.Ch == '%').ToList();
        Assert.Equal($"{percent}%", string.Concat(label.Select(c => c.Ch)));
        Assert.All(label, c => Assert.Equal(Bg(CampbellInk), c.Fg));
    }

    [Fact]
    public void UsageMeter_PercentOnAYellowFill_StaysBlack()
        // White has 2.6:1 at most on Campbell yellow.
        => Assert.All(Cells(UsageMeters.UsageMeter(40, null, "33", 10, Campbell)).Take(3), c => Assert.Equal(Bg(RGBAColor32.Black), c.Fg));

    [Theory]
    [InlineData("32", 40, "97;42")]
    [InlineData("31", 85, "97;41")]
    public void UsageMeter_WithoutABackground_PercentOnTheFillIsWhite(string col, double percent, string escape)
        => Assert.Contains($"{ESC}[{escape}m{percent}%", UsageMeters.UsageMeter(percent, null, col, 10, TerminalPalette.Nominal));

    [Theory]
    [InlineData(0.40, 10, 3, true)]    // 32 eighths: cells 0 to 3 whole
    [InlineData(0.40, 10, 4, false)]   // cell 4 is the track
    [InlineData(0.25, 10, 1, true)]    // 20 eighths: cells 0 and 1 whole
    [InlineData(0.25, 10, 2, false)]   // cell 2 is the edge, half covered
    [InlineData(0.39375, 10, 3, true)] // 31.5 eighths rounds up to 32: cell 3 whole
    [InlineData(0.0, 10, 0, false)]
    [InlineData(1.0, 10, 9, true)]
    public void MarkerOnWholeFill_FollowsCellMetersEighths(double fraction, int cells, int cell, bool expected)
        => Assert.Equal(expected, UsageMeters.MarkerOnWholeFill(fraction, cells, cell));

    [Fact]
    public void UsageMeter_WithADarkBackground_MarkerOnTheTrackIsWhite()
        // 7 % fills under one cell; the pace's ┃ is on the fourth, the track.
        => Assert.StartsWith("38;2;242;242;242", MarkerEscape(UsageMeters.UsageMeter(7, 0.3, "32", 10, Campbell)));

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
