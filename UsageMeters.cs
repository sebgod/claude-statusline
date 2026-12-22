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
    /// the 16 slots. The ┃ and the % share one ink, the palette's bright white (#F2F2F2 on Campbell, softer than pure white) or
    /// black, whichever reads better on the tint (<see cref="InkOn"/>). The ┃ sits inside the
    /// track; on a ░ track its cell was bare terminal background, a dark gap either side of it (2026-12-19). On a whole cell of the
    /// fill it keeps that ink where it has 3:1, else it is the other of white and black (<see cref="MarkerOnWholeFill"/>): a
    /// white ┃ on Campbell yellow (2.3:1) is black (8:1). CellMeter's own fallback there is the track's colour, a notch that read
    /// as a gap in the fill, not as the marker (2026-12-21). The % starts
    /// on the bar's first cell, CellMeter's place for a label on a background track, so a small one crosses the fill's edge. It
    /// keeps the ink on every cell where that has 3:1, as the ┃ does (<see cref="KeepInk"/>), so a 7% on green is white throughout
    /// and not a black 7 beside a white % (2026-12-23); on yellow, where white has under 3:1, it is black. Where the %
    /// or the ┃ sits on the fill's edge cell, that cell's background is the track mixed toward the fill by the eighths it covers (Console.Lib 7.1), so the edge moves through the % in eighths and does
    /// not jump a whole cell at the half.</para>
    /// <para><b>Background unknown: a ░ track.</b> No tint can be chosen for a theme that is not known, so the track is a ░ in the
    /// bar's colour on the terminal's own background and the fill's edge a quarter shade (CellMeter's shade track), in the theme's
    /// own slots (Sgr16), which read on a dark and a light theme alike. The ┃ is white on the fill (<see cref="MarkerOnFill"/>) and
    /// keeps the bar's colour on the track; the % on the fill is white by the same 3:1 rule as above, else black.</para>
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

        if (palette.Background is RGBAColor32 background)
        {
            var shown = palette.Shown(colour, mode);
            var track = TrackTint(background, shown);
            var white = palette[SgrColor.BrightWhite];
            var ink = InkOn(track, white);
            var marker = ink;
            if (pace is double at && MarkerOnWholeFill(fraction, cells, MarkerCell(at, cells)) && RGBAColor32.ContrastRatio(ink, shown) < InkContrast)
            {
                marker = InkOn(shown, white);   // the other of white and black, which has the more on the fill
            }
            var tinted = new LineViewport(cells, ColorMode.TrueColor, palette);
            CellMeter.Paint(tinted, area, fraction, pace, new VtStyle(shown, default), new VtStyle(default, track),
                new VtStyle(marker, default), label, new VtStyle(ink, default), CellMeterTrack.Background);
            string bar = tinted.ToString();
            for (int eighths = 0; eighths <= 8; eighths++)   // all that can lie under a cell: the track, its mixes toward the fill, the fill
            {
                bar = KeepInk(bar, ink, RGBAColor32.Mix(track, shown, eighths / 8f), ColorMode.TrueColor, palette);
            }
            return MergeSgrRuns(bar);
        }

        var onFill = alarm ? palette[SgrColor.BrightWhite] : RGBAColor32.White;   // in the 16 colours White is the bright white slot already
        bool markWhite = pace is double p && MarkerOnFill(fraction, cells, MarkerCell(p, cells));
        var viewport = new LineViewport(cells, mode, palette);
        CellMeter.Paint(viewport, area, fraction, pace, new VtStyle(colour, default), new VtStyle(default, colour),
            markWhite ? new VtStyle(onFill, default) : default, label, new VtStyle(RGBAColor32.Black, default), CellMeterTrack.Shade);
        return MergeSgrRuns(KeepInk(viewport.ToString(), onFill, colour, mode, palette));
    }

    /// <summary>How far the track's tint goes from the terminal's background toward the bar's colour. A third reads as the
    /// bar's own colour, dimmed, on a dark theme and a pale wash of it on a light one; winget divides its accent colour by
    /// three instead, which is the same on black and a dark band on a light theme.</summary>
    internal const float TrackTintFraction = 1f / 3;

    /// <summary>The track of a bar in <paramref name="shown"/> (the colour as the terminal shows it) on a terminal whose
    /// background is <paramref name="background"/>.</summary>
    internal static RGBAColor32 TrackTint(RGBAColor32 background, RGBAColor32 shown) => RGBAColor32.Mix(background, shown, TrackTintFraction);

    /// <summary>The ink of the ┃ and the % on <paramref name="ground"/>: <paramref name="white"/> (the palette's bright white) or
    /// black, whichever has the more contrast on it.</summary>
    internal static RGBAColor32 InkOn(RGBAColor32 ground, RGBAColor32 white)
        => RGBAColor32.ContrastRatio(white, ground) >= RGBAColor32.ContrastRatio(RGBAColor32.Black, ground) ? white : RGBAColor32.Black;

    /// <summary>Under this contrast on what lies under it the ink changes colour: CellMeter's own threshold for its marker (private
    /// there), and here the label's too. Campbell's bright white has 3.06:1 on its green, so nothing dimmer would hold there.</summary>
    internal const double InkContrast = 3.0;

    /// <summary>CellMeter asks 4.5:1 of a label and swaps it to pure black or white under that, which on a green bar made the
    /// digits on the fill black and the rest, on the track, white. This puts <paramref name="ink"/> back on the cells of
    /// <paramref name="bar"/> (CellMeter's own line, one escape per cell) that lie on <paramref name="ground"/>, where it has
    /// <see cref="InkContrast"/> as the terminal shows the two. Done on the line because CellMeter takes no threshold; if it
    /// grows one, this goes.</summary>
    internal static string KeepInk(string bar, RGBAColor32 ink, RGBAColor32 ground, ColorMode mode, TerminalPalette palette)
    {
        if (RGBAColor32.ContrastRatio(palette.Shown(ink, mode), palette.Shown(ground, mode)) < InkContrast) { return bar; }
        string kept = new VtStyle(ink, ground).Apply(mode);
        return bar.Replace(new VtStyle(RGBAColor32.Black, ground).Apply(mode), kept)
                  .Replace(new VtStyle(RGBAColor32.White, ground).Apply(mode), kept);
    }

    /// <summary>The cell the ┃ for <paramref name="pace"/> (0 to 1) is drawn in: CellMeter's rule, kept inside the bar at 0 and 1.</summary>
    internal static int MarkerCell(double pace, int cells) => (int)Math.Clamp(Math.Floor(pace * cells), 0, cells - 1);

    /// <summary>Whether the marker's <paramref name="cell"/> is a whole cell of the fill on a tinted track: the fill is drawn to
    /// an eighth of a cell (a half eighth rounding up), and only the cells before its edge are whole. The edge cell is not: under
    /// it CellMeter mixes the track toward the fill and itself picks white or black where the ┃ would not read. CellMeter's own
    /// rule, kept here, as <see cref="MarkerOnFill"/> is, because it exposes no query for it; if the library grows one, this goes.</summary>
    internal static bool MarkerOnWholeFill(double fraction, int cells, int cell)
        => cell < (int)Math.Round(fraction * cells * 8, MidpointRounding.AwayFromZero) / 8;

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
