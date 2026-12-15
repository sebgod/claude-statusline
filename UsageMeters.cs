using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;
using static Ansi;

/// <summary>The usage bars (💬, ⏳, 📅) and their narrow form.</summary>
internal static class UsageMeters
{
    internal const int UsageBarCells = 10;   // every usage bar (💬, ⏳, 📅) is this wide, one size for all three: a cell is 10% and a quarter 2.5%, so it reads as a ruler

    /// <summary>A usage bar's narrow form, for a line without room for <see cref="UsageMeter"/>: the used share as a
    /// whole number and %, rounded as the bar's own label is, in the bar's severity colour <paramref name="col"/>, so
    /// green, yellow, red and the hot-pink alarm all survive the step down. The ┃ does not.</summary>
    internal static string UsageNumber(double usedPct, string col) => Color(col, $"{(int)Math.Round(Math.Clamp(usedPct, 0, 100))}%");

    /// <summary>A usage bar, painted by Console.Lib's <c>CellMeter</c> (the <c>Shade</c> track) into a one-line viewport: the used
    /// share as a fill, a ░ track, a ┃ where an even pace would be by now (<paramref name="pace"/>, 0 to 1; none when null) and the
    /// used % as its label, all in the severity colour <paramref name="col"/>. The library places the label, judges its contrast on
    /// the palette (<paramref name="palette"/>: the pipeline passes <see cref="UsagePalette"/>'s, the tab's real one where that is known, else Campbell assumed; a test <c>TerminalPalette.Nominal</c>) and shades the fill's edge. The ┃ is white on the fill and keeps the bar's
    /// colour on the track, unless that colour would not read there (<see cref="MarkerWhiteOnTrack"/>): CellMeter has one marker style
    /// for both, so it is given white only when the marker's cell lies on the fill (by the library's own rule) or that holds. Severity codes 32, 33 and 31 are written as those theme slots (Sgr16). The alarm tier, hot-pink,
    /// has no slot of the 16, so its bar is painted in true colour, #FF0087, and is not bold.</summary>
    internal static string UsageMeter(double usedPct, double? pace, string col, int cells, TerminalPalette palette)
    {
        bool alarm = col == HotPink;
        var colour = col switch { "32" => SgrColor.Green.ToRgba(), "33" => SgrColor.Yellow.ToRgba(), "31" => SgrColor.Red.ToRgba(), _ => new RGBAColor32(0xFF, 0x00, 0x87, 0xFF) };
        double fraction = Math.Clamp(usedPct, 0, 100) / 100;
        var mode = alarm ? ColorMode.TrueColor : ColorMode.Sgr16;
        bool markWhite = false;
        if (pace is double p)
        {
            int cell = (int)Math.Clamp(Math.Floor(p * cells), 0, cells - 1);
            markWhite = MarkerOnFill(fraction, cells, cell) || MarkerWhiteOnTrack(palette.Shown(colour, mode), palette.Background);
        }
        var viewport = new LineViewport(cells, mode, palette);
        CellMeter.Paint(viewport, new Rect<int>(0, 0, cells, 1), fraction, pace, new VtStyle(colour, default), new VtStyle(default, colour),
            markWhite ? new VtStyle(new RGBAColor32(0xFF, 0xFF, 0xFF, 0xFF), default) : default,
            $"{(int)Math.Round(Math.Clamp(usedPct, 0, 100))}%", new VtStyle(new RGBAColor32(0, 0, 0, 0xFF), default), CellMeterTrack.Shade);
        return MergeSgrRuns(viewport.ToString());
    }

    /// <summary>Whether the marker's <paramref name="cell"/> lies on the fill. This is CellMeter's own rule (the fill is drawn to
    /// a quarter of a cell, a half quarter rounding up, and a cell with two or more quarters filled counts as fill), kept in this one
    /// place because CellMeter exposes no query for it; if the library grows one, this goes.</summary>
    internal static bool MarkerOnFill(double fraction, int cells, int cell)
        => Math.Round(fraction * cells * 4, MidpointRounding.AwayFromZero) - cell * 4 >= 2;

    /// <summary>CellMeter's label contrast (private there): under it, the % takes another colour.</summary>
    internal const double LabelContrast = 4.5;

    /// <summary>Whether the ┃ on the track is given white: where the bar's colour as the terminal shows it (<paramref name="shown"/>)
    /// has under the <see cref="LabelContrast"/> a label needs on the terminal's <paramref name="background"/>, which is where the %
    /// on the track turns white too (red on Campbell, 3.2:1). CellMeter keeps the marker's own colour down to 3:1, so without this a
    /// red ┃ just past a red fill read as more fill (2026-12-13). Where white itself would not read (a light theme) CellMeter swaps it
    /// for black, as it does the %. Nothing is judged where the palette does not know the background.</summary>
    internal static bool MarkerWhiteOnTrack(RGBAColor32 shown, RGBAColor32? background)
        => background is RGBAColor32 bg && RGBAColor32.ContrastRatio(shown, bg) < LabelContrast;

    /// <summary>CellMeter's line carries one SGR escape per cell; this folds a run of cells in one colour back into one escape,
    /// as the old UsageBar wrote it. A repeated escape that follows only text (with or without a reset in between) is dropped,
    /// which cannot change what is drawn.</summary>
    internal static string MergeSgrRuns(string s)
    {
        var again = new System.Text.RegularExpressions.Regex(@"(\x1b\[[0-9;]*m)([^\x1b]*?)(?:\x1b\[0m)?\1");
        string prev;
        do { prev = s; s = again.Replace(s, "$1$2"); } while (s != prev);
        return s;
    }
}

/// <summary>The palette the bars are judged on, read once, and only when a bar is drawn: the real palette of the Windows Terminal tab where that is known, else the 16 colours of Campbell, assumed (no foreground or background).</summary>
internal static class UsagePalette
{
    public static readonly Lazy<TerminalPalette> Value = new(TerminalPalette.FromEnvironment);
}
