using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VibeUsage.App.Shell;
using VibeUsage.App.State;
using VibeUsage.Backend;
using VibeUsage.Display;
using Xunit;

namespace VibeUsage.App.Tests;

public class UsageQueryTests
{
    private static readonly TimeZoneInfo Shanghai = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 15, 42, 0, TimeSpan.FromHours(8));

    [Fact]
    public void TodayStartsAtLocalMidnightInUtc() =>
        Assert.Equal(new UsageQuery.From("2026-11-28T16:00:00.000Z"), UsageQueries.For(UsageRange.Today, Now, Shanghai));

    [Theory]
    [InlineData(Period.RollingDay, 1u)]
    [InlineData(Period.SevenDays, 7u)]
    [InlineData(Period.ThirtyDays, 30u)]
    [InlineData(Period.NinetyDays, 90u)]
    public void QuickPeriodsAskForDays(Period period, uint days) =>
        Assert.Equal(new UsageQuery.Days(days), UsageQueries.For(new UsageRange(period), Now, Shanghai));

    [Fact]
    public void CustomCountsThroughTheLastDayInItsZone() =>
        Assert.Equal(new UsageQuery.Custom("2026-11-04T16:00:00.000Z", "2026-11-20T15:59:59.999Z", "Asia/Shanghai"),
            UsageQueries.For(new UsageRange(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 5)), Now, Shanghai));
}

public class DemoUsageTests
{
    private static (FakeBackend Backend, DemoData Demo) Start(string scene)
    {
        var backend = DemoBackend.Create(new DemoScenario(scene), new SynchronizationContext());
        return (backend, DemoBackend.Find(backend)!);
    }

    [Fact]
    public void TheClockIsTodayAtFifteenFortyTwo()
    {
        var (backend, demo) = Start("134a");
        using var _ = backend;
        var local = TimeZoneInfo.ConvertTime(demo.Now, TimeZoneInfo.Local);
        Assert.Equal((15, 42), (local.Hour, local.Minute));
    }

    [Fact]
    public async Task TodayMatchesTheMacRender()
    {
        var (backend, demo) = Start("134a");
        using var _ = backend;
        var query = UsageQueries.For(UsageRange.Today, demo.Now, TimeZoneInfo.Local);
        var data = await backend.FetchUsageAsync(query);
        var snapshot = new UsageDisplaySnapshot(DisplayMapping.Buckets(data), UsageRange.Today, demo.Now, TimeZoneInfo.Local, names: DisplayMapping.Names(data.Names));
        Assert.Equal("$41.20", RecentUsageNumber.Cost(snapshot.Total.Cost));
        Assert.Equal("65.5M", RecentUsageNumber.Tokens(snapshot.Total.TotalTokens));
        var activity = demo.Activity(UsageRange.Today, new UsageFilters()).Report!;
        var figures = new RecentUsageFigures(snapshot.Total, activity.Summary, new UsagePanelState());
        Assert.Equal(("3h 12m", "4h 28m"), (figures.Text(RecentRow.ActiveTime), figures.Text(RecentRow.WorkTime)));
        var chart = new RecentUsageChart(snapshot, Hero.Cost, new UsagePanelState(), activity);
        Assert.Equal(("$9.4", "9:00", "现在"), (chart.PeakLabel, chart.StartLabel, chart.EndLabel));
        Assert.Equal(["Claude", "GPT", "Gemini"], DisplayMapping.Names(data.Names)!.FilterGroups(snapshot.Grid.Slots.Count > 0 ? DisplayMapping.Buckets(data) : []).Select(g => g.Label).ToArray());
    }

    [Fact]
    public async Task NinetyDaysAreDrawnByTheWeek()
    {
        var (backend, demo) = Start("134-90d");
        using var _ = backend;
        var range = new UsageRange(Period.NinetyDays);
        var data = await backend.FetchUsageAsync(UsageQueries.For(range, demo.Now, TimeZoneInfo.Local));
        var snapshot = new UsageDisplaySnapshot(DisplayMapping.Buckets(data), range, demo.Now, TimeZoneInfo.Local);
        Assert.InRange(snapshot.Grid.Slots.Count, 13, 14);
    }

    [Fact]
    public async Task HeldAndFailedReads()
    {
        var (held, heldDemo) = Start("134q");
        using var _h = held;
        var read = held.FetchUsageAsync(UsageQueries.For(UsageRange.Today, heldDemo.Now, TimeZoneInfo.Local));
        await Task.Delay(100);
        Assert.False(read.IsCompleted);
        var (failed, failedDemo) = Start("134-unavailable");
        using var _f = failed;
        await Assert.ThrowsAsync<BackendException>(() => failed.FetchUsageAsync(UsageQueries.For(UsageRange.Today, failedDemo.Now, TimeZoneInfo.Local)));
    }

    [Fact]
    public async Task EveryUsageSceneAnswersThroughTheContract()
    {
        foreach (var scene in DemoScenes.All.Where(s => s.Id.StartsWith("134") || s.Id.StartsWith("135")))
        {
            if (scene.UsageHangs || scene.UsageFails) continue;
            var (backend, demo) = Start(scene.Id);
            using var _ = backend;
            var range = scene.Period == Period.Custom ? demo.Usage.CustomRange(scene.SingleCustomDay) : new UsageRange(scene.Period);
            var data = await backend.FetchUsageAsync(UsageQueries.For(range, demo.Now, TimeZoneInfo.Local));
            var snapshot = new UsageDisplaySnapshot(DisplayMapping.Buckets(data), range, demo.Now, TimeZoneInfo.Local,
                new UsageFilters(scene.FilterSources, scene.FilterModels, scene.FilterHosts), DisplayMapping.Names(data.Names));
            Assert.Equal(scene.EmptyUsage || scene.Usage == DemoUsageSet.None, snapshot.Total.TotalTokens == 0 && scene.FilterHosts.Length == 0);
        }
    }
}
