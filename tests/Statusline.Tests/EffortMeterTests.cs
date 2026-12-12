using static Ansi;

public class EffortMeterTests
{
    [Theory]
    [InlineData("low", "▁░░░░")]
    [InlineData("medium", "▁▃░░░")]
    [InlineData("high", "▁▃▅░░")]
    [InlineData("xhigh", "▁▃▅▇░")]
    [InlineData("max", "▁▃▅▇█")]
    [InlineData("MAX", "▁▃▅▇█")]
    [InlineData("XHigh", "▁▃▅▇░")]
    public void EffortMeter_DrawsTheBarsUpToTheLevel(string level, string cells)
        => Assert.Equal(Color("35", cells), Effort.EffortMeter(level, "35"));

    [Theory]
    [InlineData("low", "▁")]
    [InlineData("medium", "▃")]
    [InlineData("high", "▅")]
    [InlineData("xhigh", "▇")]
    [InlineData("max", "█")]
    [InlineData("High", "▅")]
    public void EffortCell_IsOneCellOnTheTrack(string level, string cell)
        => Assert.Equal($"{ESC}[35;48;5;238m{cell}{ESC}[0m", Effort.EffortCell(level, "35"));

    [Fact]
    public void UnknownLevel_FallsBackToItsOwnTextInParens()
    {
        Assert.Equal(Color("35", "(turbo)"), Effort.EffortMeter("turbo", "35"));
        Assert.Equal(Color("35", "(turbo)"), Effort.EffortCell("turbo", "35"));
    }
}
