using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using DIR.Lib;
using static Ansi;
using static Payload;
using static UsageMeters;

/// <summary>Exhaustion projections for the rate windows, and the ⏳ and 📅 segments built on them.</summary>
internal static class BurnProjection
{
    /// <summary>Three-state burn verdict for an exhaustion projection: the SGR colour it earns, and whether
    /// the window runs dry first. Red when the projected burn empties the window BEFORE it resets, yellow
    /// when the reset only just wins (headroom under a fifth of <paramref name="window"/>), green with
    /// comfortable headroom. The usage bar's fill takes this colour (see <see cref="UsageMeter"/>).</summary>
    internal static (string col, bool runsOut) BurnGauge(long exhaust, long resetAt, long window)
    {
        if (exhaust <= resetAt) { return ("31", true); }
        return exhaust - resetAt < window / 5 ? ("33", false) : ("32", false);
    }

    // ---- Off-hours-aware exhaustion projection (7d window only) ----
    // The naive projection assumed a constant 24/7 burn. In reality tokens are only spent during the working
    // day (07:30-21:00 local); outside it ("off hours", 21:00-07:30) no usage is expected. So the burn rate
    // is measured over the WORKING seconds elapsed so far, and the forward walk consumes only working
    // seconds — skipping the nightly off hours. (Weekends are still counted as working days for now.)
    //
    // This ONLY makes sense for the multi-day 7d window. The short 5h window resets within a day (often the
    // same evening), so skipping the overnight gap projects exhaustion PAST the reset — a nonsensical "you
    // won't run out" reading. The 5h window uses the plain wall-clock projection below instead.

    // Local hour-of-day (fractional) for a Unix timestamp — the projection lives in the user's local day.
    internal static double LocalHour(long ts, TimeZoneInfo tz)
    {
        var lt = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(ts), tz);
        return lt.Hour + lt.Minute / 60.0 + lt.Second / 3600.0;
    }

    // Off hours = 21:00-07:30 local, when no token usage is expected; the rest is the working window.
    internal static bool IsOffHours(long ts, TimeZoneInfo tz) { double h = LocalHour(ts, tz); return h >= 21.0 || h < 7.5; }

    // Unix time of <hour>:<minute> local on the same local day as ts.
    internal static long LocalTimeOnDay(long ts, int hour, int minute, TimeZoneInfo tz)
    {
        var lt = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(ts), tz);
        return ZoneInstant(lt.Year, lt.Month, lt.Day, hour, minute, tz);
    }

    // Unix time of a wall-clock time in tz, with the offset tz has then: what a DateTimeKind.Local DateTime gives for the local zone.
    private static long ZoneInstant(int year, int month, int day, int hour, int minute, TimeZoneInfo tz)
    {
        var wall = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, tz.GetUtcOffset(wall)).ToUnixTimeSeconds();
    }

    // 21:00 local on ts's day — the end of the working window ts sits in.
    internal static long WorkEndTs(long ts, TimeZoneInfo tz) => LocalTimeOnDay(ts, 21, 0, tz);

    // The next 07:30 local strictly after ts (start of the next working day).
    internal static long NextWorkStartTs(long ts, TimeZoneInfo tz)
    {
        long today = LocalTimeOnDay(ts, 7, 30, tz);
        if (today > ts) { return today; }
        var next = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(ts), tz).AddDays(1);
        return ZoneInstant(next.Year, next.Month, next.Day, 7, 30, tz);
    }

    /// <summary>Working-hours seconds within [from, to] (nightly off hours subtracted).</summary>
    internal static long WorkSecondsBetween(long from, long to, TimeZoneInfo tz)
    {
        long total = 0, t = from;
        while (t < to)
        {
            if (IsOffHours(t, tz)) { t = Math.Min(NextWorkStartTs(t, tz), to); }
            else
            {
                long end = Math.Min(WorkEndTs(t, tz), to);
                total += end - t;
                t = end;
            }
        }
        return total;
    }

    /// <summary>Walk <paramref name="need"/> working-hours seconds forward from <paramref name="from"/>,
    /// skipping off hours; bounded by <paramref name="capTs"/> so a tiny burn rate can't loop unbounded.</summary>
    internal static long AddWorkSeconds(long from, double need, long capTs, TimeZoneInfo tz)
    {
        long t = from;
        while (need > 0 && t < capTs)
        {
            if (IsOffHours(t, tz)) { t = NextWorkStartTs(t, tz); continue; }
            long chunkEnd = WorkEndTs(t, tz);
            long chunk = chunkEnd - t;
            if (chunk >= need) { return t + (long)Math.Round(need); }
            need -= chunk;
            t = chunkEnd;
        }
        return Math.Min(t, capTs);
    }

    /// <summary>Off-hours-aware exhaustion time: burn rate measured over working seconds elapsed since
    /// <paramref name="start"/>, then projected forward over working seconds only. Returns 0 when no working
    /// time has elapsed yet, so the caller shows no projection.</summary>
    internal static long ProjectExhaustWorkHours(long start, long now, double usedPct, long capTs, TimeZoneInfo tz)
    {
        long onElapsed = WorkSecondsBetween(start, now, tz);
        if (onElapsed <= 0 || usedPct <= 0) { return 0; }
        double rate = usedPct / onElapsed;          // % per working second
        double need = (100 - usedPct) / rate;       // working seconds to spend the rest
        return AddWorkSeconds(now, need, capTs, tz);
    }

    /// <summary>Naive constant-rate (24/7 wall-clock) exhaustion time: burn rate measured over the wall-clock
    /// seconds elapsed since <paramref name="start"/>, projected forward at the same rate — no off-hours
    /// skipping. This is the right model for the short 5h window, which resets within a day. Returns 0 when no
    /// time has elapsed or nothing has been used, so the caller shows no projection.</summary>
    internal static long ProjectExhaustLinear(long start, long now, double usedPct)
    {
        long elapsed = now - start;
        if (elapsed <= 0 || usedPct <= 0) { return 0; }
        double rate = usedPct / elapsed;            // % per wall-clock second
        double need = (100 - usedPct) / rate;       // wall-clock seconds to spend the rest
        return now + (long)Math.Round(need);
    }

    /// <summary>The ⏳ (5h) and 📅 (7d) rate-limit segments, each null if the payload carries no data for its window.
    /// Each comes in two forms. Full reads "&lt;window&gt;&lt;usage bar&gt; 🔄&lt;resets-at&gt;"; Narrow, for a line
    /// without room for the bar, has the used % in the bar's colour in its place (<see cref="UsageNumber"/>) and keeps
    /// the 🔄. In the full form the bar (see
    /// <see cref="UsageMeter"/>, which always writes the used %) stands in for the projected dry-at time it replaced. Its ┃ is
    /// the even pace by the same model as the exhaustion projection that colours it (wall clock for 5h,
    /// working hours for 7d), so fill past the ┃ and a red fill always agree.</summary>
    internal static ((string Full, string Narrow)? Five, (string Full, string Narrow)? Week) RateSegments(JsonElement root, long now, TimeZoneInfo tz, Func<TerminalPalette> palette)
    {
        (string Full, string Narrow)? fiveSeg = null, weekSeg = null;

        if (UsedPct(root, "five_hour") is double fiveWp)
        {
            int fiveW = (int)Math.Round(fiveWp);
            long? rst = ResetAt(root, "five_hour");
            double? pace = null;
            bool runsOut = false, tight = false, critical = false;
            if (rst is long r5)
            {
                pace = Math.Clamp((double)(now - (r5 - 5 * 3600)) / (5 * 3600), 0, 1);
                if (fiveW >= 10)
                {
                    long exhaust = ProjectExhaustLinear(r5 - 5 * 3600, now, fiveWp);
                    if (exhaust > now)
                    {
                        var (gcol, ro) = BurnGauge(exhaust, r5, 5 * 3600);
                        runsOut = ro;
                        tight = gcol == "33";
                        // Dry within 15 minutes while the reset is still >15 minutes out: the reset
                        // won't rescue this session — escalate the whole segment past red to the alarm
                        // tier. (Reset within 15 minutes is NOT critical: relief arrives first.)
                        critical = exhaust <= now + 900 && r5 > now + 900;
                    }
                }
            }
            // The fill takes the worse of the two pressure signals: how much is used, and how the burn projects.
            string col = critical ? HotPink : runsOut || fiveW >= 80 ? "31" : fiveW >= 50 || tight ? "33" : "32";
            // The reset only earns its width once the budget is under pressure — with a green bar there is
            // nothing to wait for. It appears as soon as EITHER the percentage or the burn projection leaves
            // green, so a high percentage still surfaces it even when the projection is suppressed (< 10%
            // used, or no reset in the payload).
            string reset = rst is long r5b && col != "32" ? " 🔄" + FmtTime(r5b, "HH:mm", tz) : "";
            fiveSeg = ("⏳" + UsageMeter(fiveWp, pace, col, UsageBarCells, palette()) + reset, "⏳" + UsageNumber(fiveWp, col) + reset);
        }

        if (UsedPct(root, "seven_day") is double weekWp)
        {
            int weekW = (int)Math.Round(weekWp);
            long? rst = ResetAt(root, "seven_day");
            double? pace = null;
            bool runsOut = false, tight = false;
            if (rst is long rw)
            {
                // Even pace in working hours, as the projection counts them: nights are not expected to burn.
                long start = rw - 7L * 24 * 3600;
                long total = WorkSecondsBetween(start, rw, tz);
                if (total > 0) { pace = Math.Clamp((double)WorkSecondsBetween(start, Math.Min(now, rw), tz) / total, 0, 1); }
                if (weekW >= 10)
                {
                    long exhaust = ProjectExhaustWorkHours(start, now, weekWp, now + 30L * 86400, tz);
                    if (exhaust > now)
                    {
                        var (gcol, ro) = BurnGauge(exhaust, rw, 7L * 24 * 3600);
                        runsOut = ro;
                        tight = gcol == "33";
                    }
                }
            }
            string col = runsOut || weekW >= 80 ? "31" : weekW >= 50 || tight ? "33" : "32";
            // Same rule as the 5h window above: hidden while comfortably green, shown the moment it matters.
            string reset = rst is long rwb && col != "32" ? " 🔄" + FmtTime(rwb, "ddd HH:mm", tz) : "";
            weekSeg = ("📅" + UsageMeter(weekWp, pace, col, UsageBarCells, palette()) + reset, "📅" + UsageNumber(weekWp, col) + reset);
        }

        return (fiveSeg, weekSeg);
    }
}
