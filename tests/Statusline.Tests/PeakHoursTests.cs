using static Ansi;

public class PeakHoursTests
{
    // 2026-12-14 is a Monday, the 18th a Friday, the 19th a Saturday, the 20th a Sunday.
    private static long Utc(int d, int h, int m = 0) => new DateTimeOffset(2026, 12, d, h, m, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    [Fact]
    public void InsideWeekdayPeak_IsFireWithTheTimeToTheEnd() => Assert.Equal(Color("31", "🔥 4h0m"), PeakHours.PeakSegment(Utc(14, 15)));

    [Fact]
    public void LastHourOfPeak_IsTheSunsetInMinutes() => Assert.Equal(Color("33", "🌇 30m"), PeakHours.PeakSegment(Utc(14, 18, 30)));

    [Fact]
    public void BeforeThirteenUtc_IsSleepWithTheTimeToThePeak() => Assert.Equal(Color("32", "💤 3h0m"), PeakHours.PeakSegment(Utc(14, 10)));

    [Fact]
    public void WithinAnHourOfThePeak_IsTheSunriseInMinutes() => Assert.Equal(Color("33", "🌅 30m"), PeakHours.PeakSegment(Utc(14, 12, 30)));

    [Fact]
    public void WeekdayAfterPeak_CountsToTomorrowThirteen() => Assert.Equal(Color("32", "💤 18h0m"), PeakHours.PeakSegment(Utc(14, 19)));

    [Fact]
    public void FridayAfterNineteen_CountsToMonday() => Assert.Equal(Color("32", "💤 2d17h"), PeakHours.PeakSegment(Utc(18, 19, 30)));

    [Fact]
    public void Saturday_CountsToMonday() => Assert.Equal(Color("32", "💤 2d1h"), PeakHours.PeakSegment(Utc(19, 12)));

    [Fact]
    public void Sunday_CountsToMonday() => Assert.Equal(Color("32", "💤 17h0m"), PeakHours.PeakSegment(Utc(20, 20)));

    [Fact]
    public void SaturdayAfternoon_IsNotPeak() => Assert.Equal(Color("32", "💤 1d22h"), PeakHours.PeakSegment(Utc(19, 15)));

    [Fact]
    public void Countdown_MinutesUnderAnHour() => Assert.Equal(Color("33", "🌅 1m"), PeakHours.PeakSegment(Utc(14, 12, 59)));

    [Fact]
    public void Countdown_HoursAndMinutes() => Assert.Equal(Color("32", "💤 23h59m"), PeakHours.PeakSegment(Utc(13, 13, 1)));   // Sunday

    [Fact]
    public void Countdown_DaysAndHours() => Assert.Equal(Color("32", "💤 2d1h"), PeakHours.PeakSegment(Utc(19, 12)));
}
