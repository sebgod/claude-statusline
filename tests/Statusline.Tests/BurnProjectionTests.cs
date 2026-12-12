public class BurnProjectionTests
{
    // A fixed +02:00 zone with no DST, so local times are the same on every machine.
    private static readonly TimeZoneInfo Tz = TimeZoneInfo.CreateCustomTimeZone("test+2", TimeSpan.FromHours(2), "test+2", "test+2");

    /// <summary>Unix time of a local wall-clock time in <see cref="Tz"/>.</summary>
    private static long Local(int d, int h, int m = 0) => new DateTimeOffset(2026, 12, d, h, m, 0, TimeSpan.FromHours(2)).ToUnixTimeSeconds();

    [Theory]
    [InlineData(100, 200, 500, "31", true)]    // dry before the reset
    [InlineData(200, 200, 500, "31", true)]    // exactly at the reset counts as dry
    [InlineData(250, 200, 500, "33", false)]   // 50 of headroom, under a fifth (100) of the window
    [InlineData(299, 200, 500, "33", false)]
    [InlineData(300, 200, 500, "32", false)]   // a fifth of the window or more
    [InlineData(900, 200, 500, "32", false)]
    public void BurnGauge_ByHeadroom(long exhaust, long reset, long window, string col, bool runsOut)
        => Assert.Equal((col, runsOut), BurnProjection.BurnGauge(exhaust, reset, window));

    [Fact]
    public void WorkSecondsBetween_WithinOneWorkingDay() => Assert.Equal(4 * 3600, BurnProjection.WorkSecondsBetween(Local(14, 8), Local(14, 12), Tz));

    [Fact]
    public void WorkSecondsBetween_OffHoursCountNothing() => Assert.Equal(0, BurnProjection.WorkSecondsBetween(Local(14, 22), Local(15, 7), Tz));

    [Fact]
    public void WorkSecondsBetween_AcrossMidnightSkipsTheNight()
        => Assert.Equal(3600 + 1800, BurnProjection.WorkSecondsBetween(Local(14, 20), Local(15, 8), Tz));   // 20:00-21:00 and 07:30-08:00

    [Fact]
    public void WorkSecondsBetween_AFullDayIsThirteenAndAHalfHours() => Assert.Equal(48600, BurnProjection.WorkSecondsBetween(Local(14, 0), Local(15, 0), Tz));

    [Fact]
    public void AddWorkSeconds_StaysInTheDayWhenItFits() => Assert.Equal(Local(14, 9), BurnProjection.AddWorkSeconds(Local(14, 8), 3600, Local(30, 0), Tz));

    [Fact]
    public void AddWorkSeconds_SkipsTheNight() => Assert.Equal(Local(15, 8, 30), BurnProjection.AddWorkSeconds(Local(14, 20), 7200, Local(30, 0), Tz));

    [Fact]
    public void AddWorkSeconds_IsBoundedByTheCap() => Assert.Equal(Local(15, 2), BurnProjection.AddWorkSeconds(Local(14, 20), 7200, Local(15, 2), Tz));

    [Fact]
    public void ProjectExhaustLinear_ProjectsTheSameRateForward()
        => Assert.Equal(3600 + 32400, BurnProjection.ProjectExhaustLinear(0, 3600, 10));   // 10% an hour: 90% more is 9 hours

    [Theory]
    [InlineData(100, 100, 10)]   // no time elapsed
    [InlineData(200, 100, 10)]   // clock before the start
    [InlineData(0, 100, 0)]      // nothing used
    public void ProjectExhaustLinear_NoProjectionWithoutData(long start, long now, double used)
        => Assert.Equal(0, BurnProjection.ProjectExhaustLinear(start, now, used));

    [Fact]
    public void ProjectExhaustWorkHours_WalksOverTheNight()
        // 10% in 2 working hours (08:00-10:00): 18 more working hours. 11 remain today, 7 more start at 07:30 next day: 14:30.
        => Assert.Equal(Local(15, 14, 30), BurnProjection.ProjectExhaustWorkHours(Local(14, 8), Local(14, 10), 10, Local(30, 0), Tz));

    [Fact]
    public void ProjectExhaustWorkHours_NoWorkingTimeElapsedGivesNothing()
        => Assert.Equal(0, BurnProjection.ProjectExhaustWorkHours(Local(14, 22), Local(14, 23), 10, Local(30, 0), Tz));

    [Fact]
    public void ProjectExhaustWorkHours_NothingUsedGivesNothing()
        => Assert.Equal(0, BurnProjection.ProjectExhaustWorkHours(Local(14, 8), Local(14, 10), 0, Local(30, 0), Tz));
}
