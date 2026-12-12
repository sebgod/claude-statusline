using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;

/// <summary>ANSI SGR colour and OSC 8 hyperlink helpers, and the colour codes the line shares.</summary>
internal static class Ansi
{
    internal const char ESC = (char)27;   // ANSI/OSC escape
    internal const string HotPink = "38;5;198;1";   // bold hot-pink: Fable's colour AND the alarm tier past red
    internal const string HotPinkBright = "38;5;205;1";   // Fable's colour one step lighter: its effort bar at max
    internal const string Gray = "38;5;245";        // light gray: a watermark tier for metadata, not data
    internal const string MergedPurple = "38;5;135";   // a merged PR's number (#af5fff, near GitHub's merged #a371f7); 5.5:1 on Campbell's background

    /// <summary>Wrap text in an ANSI SGR colour then reset.</summary>
    internal static string Color(string code, string text) => $"{ESC}[{code}m{text}{ESC}[0m";

    /// <summary>OSC 8 hyperlink: ESC ]8;;URL ST  text  ESC ]8;; ST  (ST = ESC \).</summary>
    internal static string Osc8(string url, string text) => $"{ESC}]8;;{url}{ESC}\\{text}{ESC}]8;;{ESC}\\";

    /// <summary>A <c>file://</c> URI for a directory path (so an OSC 8 link opens it in Explorer);
    /// false if the path can't be represented as one.</summary>
    internal static bool TryFolderUri(string path, out string uri)
    {
        uri = "";
        try { uri = new Uri(path).AbsoluteUri; return true; }
        catch { return false; }
    }
}
