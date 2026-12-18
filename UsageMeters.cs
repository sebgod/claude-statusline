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

    /// <summary>A usage bar, painted by Console.Lib's <c>CellMeter</c> into a one-line viewport: the used share as a fill, a track,
    /// a ┃ where an even pace would be by now (<paramref name="pace"/>, 0 to 1; none when null) and the used % as its label, in the
    /// severity colour <paramref name="col"/>. Its track depends on whether <paramref name="palette"/> knows the terminal's
    /// background (the pipeline passes <see cref="UsagePalette"/>'s: the tab's real one under Windows Terminal, else Campbell
    /// assumed, which knows none; a test <c>TerminalPalette.Nominal</c>, which knows none either).
    /// <para><b>Background known: a tinted track.</b> The track is a background colour, the bar's colour mixed a third of the way into
    /// the terminal's background (<see cref="TrackTint"/>), and the fill's edge an eighth block on it (CellMeter's background track,
    /// as winget draws its progress bar). Every cell is written in true colour, the palette's own colours, since a tint is none of
    /// the 16 slots. The ┃ is white or black, whichever reads better on the tint (<see cref="MarkerOnTint"/>), and sits inside the
    /// track; on a ░ track its cell was bare terminal background, a dark gap either side of it (2026-12-19). On the fill CellMeter
    /// keeps it where it has 3:1, else swaps it (a white ┃ on Campbell yellow becomes a notch in the track's colour). The % starts
    /// on the bar's first cell, CellMeter's place for a label on a background track, so a small one crosses the fill's edge, each
    /// cell's text 4.5:1 on what lies under it. Where the % or the ┃ sits on the fill's edge cell, that cell's background is the
    /// track mixed toward the fill by the eighths it covers (Console.Lib 7.1), so the edge moves through the % in eighths and does
    /// not jump a whole cell at the half.</para>
    /// <para><b>Background unknown: a ░ track.</b> No tint can be chosen for a theme that is not known, so the track is a ░ in the
    /// bar's colour on the terminal's own background and the fill's edge a quarter shade (CellMeter's shade track), in the theme's
    /// own slots (Sgr16), which read on a dark and a light theme alike. The ┃ is white on the fill (<see cref="MarkerOnFill"/>) and
    /// keeps the bar's colour on the track.</para>
    /// Severity codes 32, 33 and 31 are the theme's green, yellow and red. The alarm tier, hot-pink, has no slot of the 16, so it is
    /// #FF0087 in true colour either way. Nothing is bold.</summary>
    internal static string UsageMeter(double usedPct, double? pace, string col, int cells, TerminalPalette palette)
    {
        bool alarm = col == HotPink;
        var colour = col switch { "32" => SgrColor.Green.ToRgba(), "33" => SgrColor.Yellow.ToRgba(), "31" => SgrColor.Red.ToRgba(), _ => new RGBAColor32(0xFF, 0x00, 0x87, 0xFF) };
        double fraction = Math.Clamp(usedPct, 0, 100) / 100;
        var mode = alarm ? ColorMode.TrueColor : ColorMode.Sgr16;
        var area = new Rect<int>(0, 0, cells, 1);
        string label = $"{(int)Math.Round(Math.Clamp(usedPct, 0, 100))}%";
        var labelStyle = new VtStyle(RGBAColor32.Black, default);

        if (palette.Background is RGBAColor32 background)
        {
            var shown = palette.Shown(colour, mode);
            var track = TrackTint(background, shown);
            var tinted = new LineViewport(cells, ColorMode.TrueColor, palette);
            CellMeter.Paint(tinted, area, fraction, pace, new VtStyle(shown, default), new VtStyle(default, track),
                new VtStyle(MarkerOnTint(track), default), label, labelStyle, CellMeterTrack.Background);
            return MergeSgrRuns(tinted.ToString());
        }

        bool markWhite = pace is double p && MarkerOnFill(fraction, cells, (int)Math.Clamp(Math.Floor(p * cells), 0, cells - 1));
        var viewport = new LineViewport(cells, mode, palette);
        CellMeter.Paint(viewport, area, fraction, pace, new VtStyle(colour, default), new VtStyle(default, colour),
            markWhite ? new VtStyle(RGBAColor32.White, default) : default, label, labelStyle, CellMeterTrack.Shade);
        return MergeSgrRuns(viewport.ToString());
    }

    /// <summary>How far the track's tint goes from the terminal's background toward the bar's colour. A third reads as the
    /// bar's own colour, dimmed, on a dark theme and a pale wash of it on a light one; winget divides its accent colour by
    /// three instead, which is the same on black and a dark band on a light theme.</summary>
    internal const float TrackTintFraction = 1f / 3;

    /// <summary>The track of a bar in <paramref name="shown"/> (the colour as the terminal shows it) on a terminal whose
    /// background is <paramref name="background"/>.</summary>
    internal static RGBAColor32 TrackTint(RGBAColor32 background, RGBAColor32 shown) => RGBAColor32.Mix(background, shown, TrackTintFraction);

    /// <summary>The ┃'s colour on a tinted track: white or black, whichever has the more contrast on <paramref name="track"/>.</summary>
    internal static RGBAColor32 MarkerOnTint(RGBAColor32 track)
        => RGBAColor32.ContrastRatio(RGBAColor32.White, track) >= RGBAColor32.ContrastRatio(RGBAColor32.Black, track) ? RGBAColor32.White : RGBAColor32.Black;

    /// <summary>Whether the marker's <paramref name="cell"/> lies on the fill of a ░ track. This is CellMeter's own rule (the fill
    /// is drawn to a quarter of a cell, a half quarter rounding up, and a cell with two or more quarters filled counts as fill), kept
    /// in this one place because CellMeter exposes no query for it; if the library grows one, this goes.</summary>
    internal static bool MarkerOnFill(double fraction, int cells, int cell)
        => Math.Round(fraction * cells * 4, MidpointRounding.AwayFromZero) - cell * 4 >= 2;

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
