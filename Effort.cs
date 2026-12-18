using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;
using static Ansi;

/// <summary>The effort level beside the model name: the five-bar meter and its one-cell form.</summary>
internal static class Effort
{
    internal const string EffortScale = "▁▃▅▇█";   // the effort meter's bars: low, medium, high, xhigh, max
    internal const string EffortTrack = "48;5;238";   // the one-cell effort form's background (#444444): its scale's empty part, visible on dark and light themes

    /// <summary>An effort level's place on <see cref="EffortScale"/>: 1 for low up to 5 for max, 0 for a level it
    /// does not know.</summary>
    internal static int EffortRank(string level)
        => level.ToLowerInvariant() switch { "low" => 1, "medium" => 2, "high" => 3, "xhigh" => 4, "max" => 5, _ => 0 };

    /// <summary>The effort level drawn as a five-cell meter on <see cref="EffortScale"/>: the bars up to the level,
    /// then a ░ track cell for each level not reached, all in <paramref name="lit"/>, so low is ▁░░░░, xhigh ▁▃▅▇░
    /// and max ▁▃▅▇█. The track is the usage bars' ░ (theirs where the palette is not known): fill and track in one colour, told apart by the glyph, and
    /// a ░ lights a fraction of its cell, so it reads dimmer than a bar on any theme. A fixed grey for the levels
    /// not reached was tried first and measured as bright as the lit magenta on Campbell (1.13:1) and on One Half
    /// Light (1.16:1), and no one grey is darker than the bars on a dark theme and lighter on a light one
    /// (2026-12-12). The wide form, five columns: the line uses it when it has the room, and
    /// <see cref="EffortCell"/> when it does not. An unrecognised level falls back to its own text in parens, so a
    /// level added later renders as itself rather than vanishing.</summary>
    internal static string EffortMeter(string level, string lit)
    {
        int rank = EffortRank(level);
        return rank == 0 ? Color(lit, $"({level})") : Color(lit, EffortScale[..rank] + new string('░', EffortScale.Length - rank));
    }

    /// <summary>The effort level as one cell of <see cref="EffortScale"/>, its fill's height the level, drawn on
    /// <see cref="EffortTrack"/> so the part above the fill is the scale's empty track rather than bare terminal
    /// background: on black, the eighth ▇ leaves empty read as the gap between lines and xhigh looked like max
    /// (2026-12-12). The narrow form, one column, for a line without room for <see cref="EffortMeter"/>.
    /// Block characters rather than the 🐢🚶🏃🚀🛸 they replaced (2026-12-12): a block takes the model's colour
    /// where an emoji keeps its own palette, and reads as a level without a legend. The same "(level)" fallback,
    /// with no track.</summary>
    internal static string EffortCell(string level, string lit)
    {
        int rank = EffortRank(level);
        return rank == 0 ? Color(lit, $"({level})") : Color($"{lit};{EffortTrack}", EffortScale[rank - 1].ToString());
    }
}
