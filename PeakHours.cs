using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;
using static Ansi;

/// <summary>The peak/off-peak segment.</summary>
internal static class PeakHours
{
    /// <summary>The peak/off-peak segment with a countdown to the next state flip.
    /// Tri-state: 🔥 = in peak, 💤 = off-peak, and an amber in-between when the flip is
    /// less than an hour out — 🌅 peak about to start, 🌇 peak about to end. The 1h
    /// threshold matches the countdown's switch to bare minutes, so "shows minutes" and
    /// "transitional colour" are the same state.</summary>
    internal static string PeakSegment(long now)
    {
        var utc = DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime;
        var t13dt = new DateTime(utc.Year, utc.Month, utc.Day, 13, 0, 0, DateTimeKind.Utc);
        var t19dt = new DateTime(utc.Year, utc.Month, utc.Day, 19, 0, 0, DateTimeKind.Utc);
        long t13 = new DateTimeOffset(t13dt).ToUnixTimeSeconds();
        long t19 = new DateTimeOffset(t19dt).ToUnixTimeSeconds();

        int dow = (int)utc.DayOfWeek;          // Sun=0..Sat=6
        if (dow == 0) { dow = 7; }             // → Mon=1..Sun=7
        bool weekday = dow is >= 1 and <= 5;
        bool pkIn = weekday && now >= t13 && now < t19;

        long pkSecs;
        if (pkIn) { pkSecs = t19 - now; }
        else
        {
            long pkNext;
            if (weekday && now < t13) { pkNext = t13; }
            else
            {
                int add = dow switch { 5 => 3, 6 => 2, 7 => 1, _ => 1 };  // Fri/Sat/Sun→Mon, else tomorrow
                pkNext = new DateTimeOffset(t13dt.AddDays(add)).ToUnixTimeSeconds();
            }
            pkSecs = pkNext - now;
        }

        string cd = pkSecs < 3600 ? $"{pkSecs / 60}m"
            : pkSecs < 86400 ? $"{pkSecs / 3600}h{(pkSecs % 3600) / 60}m"
            : $"{pkSecs / 86400}d{(pkSecs % 86400) / 3600}h";
        bool near = pkSecs < 3600;
        return pkIn
            ? (near ? Color("33", $"🌇 {cd}") : Color("31", $"🔥 {cd}"))
            : (near ? Color("33", $"🌅 {cd}") : Color("32", $"💤 {cd}"));
    }
}
