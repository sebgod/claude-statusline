using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;
using ConsoleSize = Console.Lib.ConsoleSize;
using static Ansi;

/// <summary>Visible column width of a rendered line, and the clip to the terminal.</summary>
internal static class LineWidth
{
    /// <summary>Column width of one rune. Emoji are double-width; the variation selector and ZWJ that
    /// glue sequences together contribute nothing. The explicit BMP list is the Emoji_Presentation set
    /// — codepoints below U+1F300 that still render wide, ⏳ (U+23F3) among them. Without it a BMP
    /// emoji would be counted as one column and the clip would land a column late.</summary>
    internal static int RuneWidth(Rune r)
    {
        int v = r.Value;
        if (v is 0xFE0F or 0x200D) { return 0; }
        if (v >= 0x1F300) { return 2; }
        if (v is >= 0x23E9 and <= 0x23F3 or >= 0x2648 and <= 0x2653 or >= 0x26F2 and <= 0x26F3
            or >= 0x270A and <= 0x270B or >= 0x2753 and <= 0x2755 or >= 0x2795 and <= 0x2797
            or >= 0x2B1B and <= 0x2B1C) { return 2; }
        if (v is 0x231A or 0x231B or 0x25FD or 0x25FE or 0x2614 or 0x2615 or 0x267F or 0x2693
            or 0x26A1 or 0x26AA or 0x26AB or 0x26BD or 0x26BE or 0x26C4 or 0x26C5 or 0x26CE
            or 0x26D4 or 0x26EA or 0x26F5 or 0x26FA or 0x26FD or 0x2705 or 0x2728 or 0x274C
            or 0x274E or 0x2757 or 0x27B0 or 0x27BF or 0x2B50 or 0x2B55) { return 2; }
        return 1;
    }

    /// <summary>Walk a rendered line, counting only what the terminal actually prints: ANSI CSI (colour)
    /// and OSC (hyperlink) sequences are skipped wholesale. Returns the visible column width. When
    /// <paramref name="stopAt"/> is non-negative the walk stops as soon as the NEXT glyph would push past
    /// it, reporting the index to cut at in <paramref name="cut"/> — always a rune boundary outside any
    /// escape sequence, so a cut can sever neither a surrogate pair nor a control sequence.</summary>
    internal static int Walk(string text, int stopAt, out int cut)
    {
        int width = 0;
        cut = text.Length;
        for (int i = 0; i < text.Length;)
        {
            if (text[i] == ESC)
            {
                int j = i + 1;
                if (j < text.Length && text[j] == '[')
                {
                    // CSI: parameter bytes, then a final byte in @-~.
                    j++;
                    while (j < text.Length && (text[j] < '@' || text[j] > '~')) { j++; }
                    i = Math.Min(j + 1, text.Length);
                }
                else if (j < text.Length && text[j] == ']')
                {
                    // OSC: runs to the ST terminator, ESC \ (two chars).
                    j++;
                    while (j < text.Length && text[j] != ESC) { j++; }
                    i = Math.Min(j + 2, text.Length);
                }
                else { i = j; }
                continue;
            }
            if (!Rune.TryGetRuneAt(text, i, out Rune rune)) { i++; continue; }   // lone surrogate
            int w = RuneWidth(rune);
            if (stopAt >= 0 && width + w > stopAt) { cut = i; return width; }
            width += w;
            i += rune.Utf16SequenceLength;
        }
        return width;
    }

    /// <summary>Visible column width of a rendered line, escapes excluded.</summary>
    internal static int VisibleWidth(string text) => Walk(text, -1, out _);

    /// <summary>Hard-clip a fully built line to a column budget, appending an ellipsis so the truncation
    /// is visible. One column is reserved for that ellipsis. The cut lands on a rune boundary outside any
    /// escape sequence (see <see cref="Walk"/>), and BOTH an SGR reset and an OSC 8 hyperlink terminator
    /// are appended: clipping inside a coloured run would otherwise bleed colour across the rest of the
    /// row, and clipping inside a hyperlink's label would leave the link open so the remainder of the row
    /// stayed clickable. Emitting either terminator when nothing is open is a harmless no-op.</summary>
    internal static string ClipToWidth(string text, int budget)
    {
        if (budget <= 2 || VisibleWidth(text) <= budget) { return text; }
        Walk(text, budget - 1, out int cut);
        return $"{text[..cut]}…{ESC}[0m{ESC}]8;;{ESC}\\";
    }

    /// <summary>The column budget for the finished line, or 0 when it can't be determined — in which case
    /// nothing is clipped, i.e. exactly the old behaviour.
    ///
    /// Claude Code's status-line payload carries no terminal width (checked against the 2.1.221 payload:
    /// cwd/model/workspace/version/output_style/cost/context_window/exceeds_200k_tokens/fast_mode/effort/
    /// thinking/rate_limits/vim/agent/remote/pr/worktree — no width anywhere), so the width is discovered
    /// here instead: COLUMNS first as a deliberate override, then the inherited console via Console.Lib's
    /// <c>ConsoleSize</c>. The status line always runs with stdout redirected to a pipe (that is how Claude
    /// Code collects the line), so <c>Console.WindowWidth</c> throws here; ConsoleSize catches that and opens
    /// <c>CONOUT$</c>, the inherited console's screen buffer, whose visible window is the real column count.
    /// Read at render time, so a live resize is followed with no width passed in from settings.json.
    /// (Until 2026-12-12 this file did the CONOUT$ read itself, in a ConsoleGeometry class.)
    ///
    /// One column is held back so a line exactly the width of the terminal cannot wrap.</summary>
    internal static int ColumnBudget()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("COLUMNS"), out int env) && env > 20) { return env - 1; }
        int console = ConsoleSize.GetWidth(fallback: 0);
        return console > 20 ? console - 1 : 0;
    }
}
