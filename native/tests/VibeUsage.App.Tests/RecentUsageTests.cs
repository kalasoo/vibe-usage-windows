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

/// <summary>The model's usage reads against a scripted backend (no WinUI): across midnight, another account, quick round trips.</summary>
public class AppModelUsageTests
{
    private sealed class Inline : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class Script
    {
        public string Key = "vu-****aaaa";
        public Func<string, Task<System.Text.Json.JsonElement>>? Usage;
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Reads = new();
    }

    private static System.Text.Json.JsonElement J(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string Bucket(DateTimeOffset start, double cost) =>
        $$"""{"source":"codex","model":"gpt","project":"p","hostname":"h","bucketStart":"{{start.ToUniversalTime():yyyy-MM-dd'T'HH:mm:ss'Z'}}","inputTokens":10,"outputTokens":5,"cachedInputTokens":5,"reasoningOutputTokens":0,"totalTokens":20,"estimatedCost":{{cost}}}""";

    private static (AppModel Model, FakeBackend Backend) Start(Script script, Func<DateTimeOffset> clock)
    {
        ShellLog.UseDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vu-app-tests"));
        SynchronizationContext.SetSynchronizationContext(new Inline());
        var backend = new FakeBackend(SynchronizationContext.Current);
        backend.Respond = (name, args) => name switch
        {
            "get_app_status" => Task.FromResult(J($$"""{"configured":true,"hostname":"h","apiUrl":"https://example.invalid","version":"0.8.0","isDev":false,"runtimeAvailable":true,"testDiagnosticsAvailable":false,"updatesAvailable":false,"apiKeyDisplay":"{{script.Key}}"}""")),
            "get_settings" => Task.FromResult(J("""{"showCostInTray":true,"showTokensInTray":false,"codexRateLimitEnabled":true,"claudeRateLimitEnabled":false,"selectedQuotaProductIds":["codex"],"quotaProductOrder":["codex"],"quotaSelectedTabId":null,"quotaSelectionInitialized":true,"zCodeQuotaRegion":"bigModel","egressMode":"auto"}""")),
            "get_cached_rate_limits" => Task.FromResult(J("""{"snapshots":[],"refreshing":false,"providers":[]}""")),
            "get_sync_state" => Task.FromResult(J("""{"status":"idle"}""")),
            "get_quota_products" => Task.FromResult(J("[]")),
            "cached_usage" or "panel_opened" => Task.FromResult(J("null")),
            "fetch_usage" => Count(script, args),
            _ => Task.FromResult(J("null")),
        };
        var model = new AppModel(backend) { Clock = clock };
        model.StartAsync().GetAwaiter().GetResult();
        return (model, backend);
    }

    private static Task<System.Text.Json.JsonElement> Count(Script script, System.Text.Json.JsonElement args)
    {
        string query = args.GetProperty("query").GetRawText();
        script.Reads.AddOrUpdate(query, 1, (_, n) => n + 1);
        return script.Usage?.Invoke(query) ?? Task.FromResult(J("""{"buckets":[],"hasAnyData":false}"""));
    }

    private static DateTimeOffset Local(int day, int hour, int minute) =>
        new(new DateTime(2026, 11, day, hour, minute, 0), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, day, hour, minute, 0)));

    [Theory]
    [InlineData(Period.Today)]
    [InlineData(Period.RollingDay)]
    public void YesterdaysFiguresNeverPassForTodays(Period period)
    {
        var now = Local(28, 23, 50);
        var script = new Script();
        script.Usage = _ => Task.FromResult(J($$"""{"buckets":[{{Bucket(Local(28, 23, 0), 7.5)}}],"hasAnyData":true}"""));
        var (model, backend) = Start(script, () => now);
        using var _ = backend;
        model.Panel.Range = new UsageRange(period);
        model.PanelOpening();
        var before = model.Figures(now);
        Assert.Equal(FiguresState.Current, before.State);
        Assert.Equal(7.5, before.Snapshot!.Total.Cost);

        // Past midnight, before the next open: not today's figures, and no 「$0 暂无数据」.
        now = Local(29, 0, 5);
        var after = model.Figures(now);
        Assert.Equal(FiguresState.Loading, after.State);
        Assert.Null(after.Snapshot);
    }

    [Fact]
    public void AnotherAccountNeverShowsThePreviousFigures()
    {
        var now = Local(29, 15, 42);
        var script = new Script();
        script.Usage = _ => Task.FromResult(J($$"""{"buckets":[{{Bucket(Local(29, 14, 0), 9)}}],"hasAnyData":true}"""));
        var (model, backend) = Start(script, () => now);
        using var _ = backend;
        model.PanelOpening();
        Assert.Equal(FiguresState.Current, model.Figures(now).State);

        // The CLI links another account through the shared config; its first read fails.
        script.Key = "vu-****bbbb";
        script.Usage = _ => Task.FromException<System.Text.Json.JsonElement>(new BackendException(new("backend", "读取失败")));
        model.PanelOpening();
        var figures = model.Figures(now);
        Assert.Equal(FiguresState.Unavailable, figures.State);
        Assert.Null(figures.Snapshot);
    }

    [Fact]
    public void APeriodStillBeingReadIsNotAskedAgain()
    {
        var now = Local(29, 15, 42);
        var script = new Script();
        var held = new TaskCompletionSource<System.Text.Json.JsonElement>();
        script.Usage = query => query.Contains("\"days\":7") ? held.Task : Task.FromResult(J("""{"buckets":[],"hasAnyData":false}"""));
        var (model, backend) = Start(script, () => now);
        using var _ = backend;
        model.SelectPeriod(new UsageRange(Period.SevenDays));
        model.SelectPeriod(new UsageRange(Period.ThirtyDays));
        model.SelectPeriod(new UsageRange(Period.SevenDays));
        Assert.Equal(1, script.Reads.Where(r => r.Key.Contains("\"days\":7")).Sum(r => r.Value));
        Assert.True(model.UsageReadPending);
        held.SetResult(J($$"""{"buckets":[{{Bucket(Local(28, 0, 0), 3)}}],"hasAnyData":true}"""));
        for (int i = 0; i < 100 && model.Figures(now).State != FiguresState.Current; i++) Thread.Sleep(10);
        Assert.Equal(FiguresState.Current, model.Figures(now).State);
        Assert.Equal(1, script.Reads.Where(r => r.Key.Contains("\"days\":7")).Sum(r => r.Value));
    }
}
