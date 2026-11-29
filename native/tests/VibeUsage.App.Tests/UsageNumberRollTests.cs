using VibeUsage.App.Panel;
using VibeUsage.Display;
using Xunit;

namespace VibeUsage.App.Tests;

public class UsageNumberRollTests
{
    private readonly UsagePanelState panel = new();
    private readonly UsageNumberRoll rolls = new();

    private void Frame(FiguresState state = FiguresState.Current, bool motion = true, long account = 0) =>
        rolls.Begin(panel, panel.Filters, account, state, motion);

    [Fact]
    public void CachedSelectionRollsOnceAndRebuildKeepsItsStart()
    {
        Frame();
        Assert.Null(rolls.Read(RecentRow.Cost, "$99.99", 99.99, 0));
        panel.Range = new(Period.SevenDays);
        Frame();
        var roll = rolls.Read(RecentRow.Cost, "$100", 100.1, 10);
        Assert.Equal(new NumberRoll("$99.99", true, 10), roll);
        Frame();
        Assert.Same(roll, rolls.Read(RecentRow.Cost, "$100", 100.1, 90));
        Assert.Null(rolls.Read(RecentRow.Cost, "$100", 100.1, 290));
        Frame();
        Assert.Null(rolls.Read(RecentRow.Cost, "$101", 101, 300));
    }

    [Fact]
    public void UncachedSelectionRollsFromVisibleNumbersButNeverFromDurationPlaceholder()
    {
        Frame();
        rolls.Read(RecentRow.Token, "2.5M", 2500000, 0);
        rolls.Read(RecentRow.ActiveTime, "1h", 3600, 0);
        rolls.Read(RecentRow.WorkTime, "2h", 7200, 0);
        panel.Range = new(Period.RollingDay);
        Frame(FiguresState.Faded);
        Frame(FiguresState.Faded);
        Assert.Null(rolls.Read(RecentRow.WorkTime, null, null, 300));
        Frame();
        Assert.Equal(new NumberRoll("2.5M", false, 600), rolls.Read(RecentRow.Token, "1M", 1000000, 600));
        Assert.Null(rolls.Read(RecentRow.ActiveTime, null, null, 600));
        Assert.Null(rolls.Read(RecentRow.WorkTime, "1h", 3600, 600));
        Frame();
        Assert.Null(rolls.Read(RecentRow.ActiveTime, "30m", 1800, 650));
    }

    [Fact]
    public void FilterRollsBothDurationsButEqualFormattedValuesConsumeTheSelection()
    {
        Frame();
        rolls.Read(RecentRow.Cost, "$100", 100.01, 0);
        rolls.Read(RecentRow.ActiveTime, "1h", 3600, 0);
        rolls.Read(RecentRow.WorkTime, "2h", 7200, 0);
        panel.Filters = new(models: ["model"]);
        Frame();
        Assert.Null(rolls.Read(RecentRow.Cost, "$100", 100.02, 1));
        Assert.NotNull(rolls.Read(RecentRow.ActiveTime, "59m", 3540, 1));
        Assert.NotNull(rolls.Read(RecentRow.WorkTime, "1h 09m", 4140, 1));
        Frame();
        Assert.Null(rolls.Read(RecentRow.Cost, "$101", 101, 2));
    }

    [Theory]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    [InlineData(false, true, 0)]
    public void ReopenAccountChangeAndReducedMotionDiscardPendingRoll(bool motion, bool sameOpen, long account)
    {
        Frame();
        rolls.Read(RecentRow.Token, "12", 12, 0);
        panel.Range = new(Period.RollingDay);
        Frame(FiguresState.Faded);
        if (!sameOpen) panel.PanelDidOpen();
        Frame(motion: motion, account: account);
        Assert.Null(rolls.Read(RecentRow.Token, "42", 42, 100));
    }

    [Fact]
    public void DigitsMatchByPlaceAcrossDecimalAndHourBoundaries()
    {
        var before = NumberRoll.Places("$ 99.19");
        var after = NumberRoll.Places("$ 109");
        Assert.Equal(before[3], after[4]);
        Assert.NotEqual(before[5], after[4]);
        Assert.NotEqual(before[2], before[3]);
        Assert.Equal(NumberRoll.Places("59m")[1], NumberRoll.Places("1h 09m")[4]);
        Assert.NotEqual(NumberRoll.Places("5h")[0], NumberRoll.Places("5m")[0]);
    }
}
