using System.Text;
using static Ansi;

public class LineWidthTests
{
    private static readonly string Tail = $"{ESC}[0m{ESC}]8;;{ESC}\\";

    [Theory]
    [InlineData('a', 1)]
    [InlineData('█', 1)]
    [InlineData('░', 1)]
    [InlineData('┃', 1)]
    [InlineData(0x23F3, 2)]   // ⏳, BMP Emoji_Presentation
    [InlineData(0x231A, 2)]
    [InlineData(0x2B50, 2)]
    [InlineData(0x1F300, 2)]
    [InlineData(0x1F525, 2)]  // 🔥
    [InlineData(0xFE0F, 0)]
    [InlineData(0x200D, 0)]
    public void RuneWidth_ByCodepoint(int cp, int width) => Assert.Equal(width, LineWidth.RuneWidth(new Rune(cp)));

    [Fact]
    public void VisibleWidth_SkipsCsiColour() => Assert.Equal(5, LineWidth.VisibleWidth($"{ESC}[38;5;198;1mhello{ESC}[0m"));

    [Fact]
    public void VisibleWidth_SkipsOsc8Links() => Assert.Equal(4, LineWidth.VisibleWidth(Osc8("https://example.com/a", "link")));

    [Fact]
    public void VisibleWidth_CountsEmojiAsTwo() => Assert.Equal(5, LineWidth.VisibleWidth("⏳abc"));

    [Fact]
    public void ClipToWidth_LeavesLineWithinBudget() => Assert.Equal("abcdef", LineWidth.ClipToWidth("abcdef", 6));

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    [InlineData(0)]
    public void ClipToWidth_LeavesTinyBudgetUntouched(int budget) => Assert.Equal("abcdef", LineWidth.ClipToWidth("abcdef", budget));

    [Fact]
    public void ClipToWidth_CutsAndAppendsEllipsisThenResets() => Assert.Equal("abcd…" + Tail, LineWidth.ClipToWidth("abcdefghij", 5));

    [Fact]
    public void ClipToWidth_NeverSplitsASurrogatePair()
    {
        string clipped = LineWidth.ClipToWidth("ab😀cd", 4);
        Assert.Equal("ab…" + Tail, clipped);
    }

    [Fact]
    public void ClipToWidth_NeverCutsInsideAnEscape()
    {
        string clipped = LineWidth.ClipToWidth($"{ESC}[31mabcdef{ESC}[0m", 4);
        Assert.Equal($"{ESC}[31mabc…" + Tail, clipped);
    }

    [Fact]
    public void ClipToWidth_ClosesAnOpenLink()
    {
        string clipped = LineWidth.ClipToWidth(Osc8("https://example.com", "abcdefgh"), 4);
        Assert.EndsWith($"…{ESC}[0m{ESC}]8;;{ESC}\\", clipped);
        Assert.Equal(4, LineWidth.VisibleWidth(clipped));
    }
}
