using System;
using System.Collections.Generic;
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
    [Theory]
    [InlineData(Hero.Cost, RecentUsageMetric.Cost)]
    [InlineData(Hero.Token, RecentUsageMetric.Token)]
    [InlineData(Hero.ActiveTime, RecentUsageMetric.ActiveTime)]
    public async Task RecentMetricSurvivesReopeningAndRestart(Hero hero, RecentUsageMetric metric)
    {
        ShellLog.UseDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vu-app-tests"));
        using var backend = DemoBackend.Create(new DemoScenario("134a"), new Inline());
        using var model = new AppModel(backend);
        await model.StartAsync();
        Assert.Equal(Hero.Cost, model.Panel.Hero);
        if (hero == Hero.Cost) await model.SetHeroAsync(Hero.Token);
        await model.SetHeroAsync(hero);
        model.ToggleDetails();
        model.PanelOpening();
        Assert.Equal(hero, model.Panel.Hero);
        Assert.False(model.Panel.DetailsExpanded);
        var saved = await backend.GetSettingsAsync();
        Assert.Equal(metric, saved.RecentUsageMetric);

        using var restartedBackend = new FakeBackend(new Inline());
        restartedBackend.Publish(new BackendEvent.SettingsChanged(saved));
        using var restarted = new AppModel(restartedBackend);
        await restarted.StartAsync();
        restarted.PanelOpening();
        Assert.Equal(hero, restarted.Panel.Hero);
    }

    [Fact]
    public async Task RapidMetricSelectionsSaveTheLastClick()
    {
        ShellLog.UseDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vu-app-tests"));
        using var backend = DemoBackend.Create(new DemoScenario("134a"), new Inline());
        using var model = new AppModel(backend);
        await model.StartAsync();
        var respond = backend.Respond!;
        var finishFirstSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Respond = async (name, args) =>
        {
            if (name == "update_setting" && args.GetProperty("change").GetProperty("recentUsageMetric").GetString() == "token")
                await finishFirstSave.Task;
            return await respond(name, args);
        };
        var first = model.SetHeroAsync(Hero.Token);
        var last = model.SetHeroAsync(Hero.ActiveTime);
        try
        {
            Assert.Equal(Hero.ActiveTime, model.Panel.Hero);
            Assert.Equal(RecentUsageMetric.Cost, (await backend.GetSettingsAsync()).RecentUsageMetric);
        }
        finally
        {
            finishFirstSave.SetResult();
        }
        await Task.WhenAll(first, last).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Hero.ActiveTime, model.Panel.Hero);
        Assert.Equal(RecentUsageMetric.ActiveTime, (await backend.GetSettingsAsync()).RecentUsageMetric);
    }

    [Fact]
    public async Task OpeningClassicKeepsItsOwnControlsAndPreservesTheModernMetric()
    {
        ShellLog.UseDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vu-app-tests"));
        using var backend = new FakeBackend(new Inline());
        await backend.UpdateSettingAsync(SettingChange.RecentUsageMetric(RecentUsageMetric.ActiveTime));
        await backend.UpdateSettingAsync(SettingChange.QuotaSelectedTabId(VibeUsage.Backend.Provider.Cursor));
        using var model = new AppModel(backend, style: new StylePreference(classic: true));
        await model.StartAsync();

        model.ClassicFilters[ClassicDimension.Project].Add("project");
        model.PanelOpening();
        Assert.Equal(Period.RollingDay, model.Panel.Range.Period);
        Assert.Equal("project", Assert.Single(model.ClassicFilters[ClassicDimension.Project]));
        Assert.Equal(VibeUsage.Backend.Provider.Cursor, model.Settings!.QuotaSelectedTabId);
        await model.SetHeroAsync(Hero.Token);
        Assert.Equal(RecentUsageMetric.ActiveTime, (await backend.GetSettingsAsync()).RecentUsageMetric);

        model.ChangeStyle(style => style.Select(InterfaceStyle.Modern));
        model.PanelOpening();
        Assert.Equal(Hero.ActiveTime, model.Panel.Hero);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("account")]
    [InlineData("server")]
    [InlineData("midnight")]
    public void AQueuedPeriodsResultCanOnlyWarmTheSessionAndDayThatReadIt(string change)
    {
        var now = Local(28, 23, 50);
        var script = new Script { DeferOpenResult = true, Usage = _ => Usage(now, 1) };
        var (model, backend) = Start(script, () => now);
        using var close = model;
        var range = new UsageRange(Period.RollingDay);
        model.Panel.Range = range;
        model.PanelOpening();
        Assert.Equal(FiguresState.Loading, model.Figures(now).State);
        Assert.Null(model.Activity().Report);
        script.DeferOpenResult = false;
        var queued = Typed(J($$"""{"context":{{script.Context}},"query":{"kind":"days","days":1},"data":{{UsageJson(now, 7)}}}"""),
            b => b.CachedUsageAsync())!;
        model.SelectPeriod(UsageRange.Today);
        if (change == "account") script.Key = "vu-****bbbb";
        if (change == "server") script.Status = Task.FromResult(Status(script.Key, "https://other.invalid"));
        if (change == "midnight") now = now.AddDays(1);
        model.PanelOpening();
        // The UI processes this event after the click away, possibly after a new open.
        if (change == "same") backend.Publish(new BackendEvent.UsageChanged(queued));
        Assert.Equal(1, model.Figures(now).Snapshot!.Total.Cost);
        now = now.AddMinutes(2);
        var held = new TaskCompletionSource<System.Text.Json.JsonElement>();
        script.Usage = _ => held.Task;
        model.SelectPeriod(range);
        if (change != "same") backend.Publish(new BackendEvent.UsageChanged(queued));
        var first = model.Figures(now);
        Assert.Equal(change == "same" ? FiguresState.Current : FiguresState.Faded, first.State);
        Assert.Equal(change == "same" ? 7 : 1, first.Snapshot!.Total.Cost);
        held.SetResult(UsageJson(now, 8));
        WaitFor(() => model.Figures(now).Snapshot?.Total.Cost == 8);
        Assert.Equal(8, model.Figures(now).Snapshot!.Total.Cost);
    }

    [Fact]
    public void RevisitedPeriodKeepsItsOwnFiguresUntilTheRefreshAnswers()
    {
        var now = Local(29, 15, 42);
        var script = new Script { Usage = _ => Usage(now, 1) };
        var (model, backend) = Start(script, () => now);
        using var close = model;
        model.PanelOpening();
        var week = new UsageRange(Period.SevenDays);
        script.Usage = _ => Usage(now, 7);
        model.SelectPeriod(week);
        var query = model.SelectionQuery;
        void Report(ActivityData? data) =>
            backend.Publish(new BackendEvent.ActivityChanged(new(query, new([], []), data)));
        Report(new(420, 840, [], 2, now.AddDays(-10)));
        // A subsequent activity refresh failed after we had shown seven minutes.
        Report(null);
        model.SelectPeriod(UsageRange.Today);
        now = now.AddMinutes(6);
        var held = new TaskCompletionSource<System.Text.Json.JsonElement>();
        script.Usage = _ => held.Task;
        var frames = new List<(FiguresState State, double? Cost, long? Active, bool Loading)>();
        model.Changed += () =>
        {
            var figures = model.Figures(now);
            var activity = model.Activity();
            frames.Add((figures.State, figures.Snapshot?.Total.Cost, activity.Report?.Summary?.ActiveSeconds, activity.Loading));
        };
        model.SelectPeriod(week);
        Assert.Equal((FiguresState.Current, 7d, 420L, false), Assert.Single(frames));
        Report(new(480, 960, [], 2, now.AddDays(-10)));
        using var finished = new ManualResetEventSlim();
        ((Inline)SynchronizationContext.Current!).Completed = finished.Set;
        held.SetResult(UsageJson(now, 8));
        Assert.True(finished.Wait(TimeSpan.FromSeconds(5)));
        ((Inline)SynchronizationContext.Current!).Completed = null;
        Assert.Equal((FiguresState.Current, 8d, 480L, false), frames[^1]);
        Assert.All(frames, frame => Assert.True(frame.State == FiguresState.Current && !frame.Loading));
    }

    [Fact]
    public void PrefetchedThirtyDaysShowsAllThreeFiguresInTheSelectionNotification()
    {
        var now = Local(29, 15, 42);
        var script = new Script();
        var (model, backend) = Start(script, () => now);
        using var close = model;
        model.PanelOpening();
        var range = new UsageRange(Period.ThirtyDays);
        var query = new UsageQuery.Days(30);
        const int count = 14400;
        var buckets = Enumerable.Range(0, count).Select(i =>
        {
            var hour = Local(29, 15, 0).AddHours(-(i / 22));
            long tokens = 38_000_000_000L / count + (i < 38_000_000_000L % count ? 1 : 0);
            int cents = 1_561_900 / count + (i < 1_561_900 % count ? 1 : 0);
            return $$"""{"source":"codex","model":"m{{i % 5}}","project":"p","hostname":"h{{i % 22}}","bucketStart":"{{hour:O}}","inputTokens":{{tokens}},"outputTokens":0,"cachedInputTokens":0,"reasoningOutputTokens":0,"totalTokens":{{tokens}},"estimatedCost":{{(cents / 100m).ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""";
        });
        var data = J("{\"desktopReadId\":17,\"hasAnyData\":true,\"buckets\":[" + string.Join(",", buckets) + "]}");
        var usage = Typed(data, b => b.FetchUsageAsync(query));
        var samples = Enumerable.Range(0, 30).Select(i => new ActivitySample(now.AddDays(-i), 240, 480)).ToArray();
        var activity = new ActivitySnapshot(query, new([], []), new(7200, 14400, samples, 2, now.AddDays(-31)), DesktopReadId: 18);

        int changes = 0;
        model.Changed += () => changes++;
        using var prepared = new ManualResetEventSlim();
        var context = (Inline)SynchronizationContext.Current!;
        context.Completed = prepared.Set;
        backend.Publish(new BackendEvent.ShortcutReady(new(script.Context, Usage: new(query, usage))));
        Assert.True(prepared.Wait(TimeSpan.FromSeconds(5)));
        context.Completed = null;
        backend.Publish(new BackendEvent.ShortcutReady(new(script.Context, Activity: activity)));
        Assert.Equal(0, changes);

        var watch = new System.Diagnostics.Stopwatch();
        bool selected = false, sentKnownId = false;
        string[]? firstDraw = null;
        bool allDrawnBeforeCommand = true;
        double numberMs = 0, activityMs = 0, replyMs = 0;
        model.Changed += () =>
        {
            if (!watch.IsRunning || firstDraw != null || model.Panel.Range != range) return;
            var figures = model.Figures(now);
            var shown = new RecentUsageFigures(figures.Snapshot?.Total, model.Activity().Report?.Summary, model.Panel);
            if (figures.State != FiguresState.Current || shown.Text(RecentRow.Cost) != "$15619.00" || shown.Text(RecentRow.ActiveTime) != "2h") return;
            allDrawnBeforeCommand &= !selected;
            firstDraw = [shown.Text(RecentRow.Cost), shown.Text(RecentRow.Token), shown.Text(RecentRow.ActiveTime)];
            numberMs = watch.Elapsed.TotalMilliseconds;
        };
        backend.Respond = (name, args) =>
        {
            Assert.Equal("select_period", name);
            if (args.GetProperty("query").GetProperty("kind").GetString() != "days") return Usage(now, 1);
            selected = true;
            sentKnownId = args.TryGetProperty("knownReadId", out var id) && id.GetUInt64() == 17;
            var start = watch.Elapsed;
            backend.Publish(new BackendEvent.ActivityChanged(activity));
            activityMs = (watch.Elapsed - start).TotalMilliseconds;
            replyMs = watch.Elapsed.TotalMilliseconds;
            return Task.FromResult(sentKnownId ? J("null") : data);
        };
        for (int i = 0; i < 6; i++)
        {
            firstDraw = null;
            selected = false;
            now = now.AddSeconds(7);
            watch.Restart();
            model.SelectPeriod(range);
            watch.Stop();
            Assert.NotNull(firstDraw);
            Assert.Equal(["$15619.00", "38B", "2h"], firstDraw);
            Assert.True(selected);
            Console.WriteLine($"30D sample {i}: click-to-figures={numberMs:F3}ms reply-ready={replyMs:F3}ms activity-event={activityMs:F3}ms handler={watch.Elapsed.TotalMilliseconds:F3}ms");
            model.SelectPeriod(UsageRange.Today);
        }
        Assert.True(allDrawnBeforeCommand && sentKnownId);

        var held = new TaskCompletionSource<System.Text.Json.JsonElement>();
        backend.Respond = (_, _) => held.Task;
        // The card has drawn today; a never-prefetched period keeps it faded while it waits.
        model.Figures(now);
        model.SelectPeriod(new UsageRange(Period.NinetyDays));
        Assert.Equal(FiguresState.Faded, model.Figures(now).State);
        Assert.True(model.Activity().Loading);
        prepared.Reset();
        context.Completed = prepared.Set;
        held.SetResult(UsageJson(now, 9));
        Assert.True(prepared.Wait(TimeSpan.FromSeconds(5)));
        context.Completed = null;
        Assert.Equal(FiguresState.Current, model.Figures(now).State);
        Assert.Equal(9, model.Figures(now).Snapshot!.Total.Cost);
    }

    private sealed class Inline : SynchronizationContext
    {
        public Action? Completed;
        public override void OperationCompleted() => Completed?.Invoke();
        public override void Post(SendOrPostCallback d, object? state) => d(state);
        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    [Fact]
    public void LateShortcutFromThePreviousAccountCannotWarmTheNewAccountsPeriod()
    {
        var now = Local(29, 15, 42);
        var script = new Script();
        var (model, backend) = Start(script, () => now);
        using var close = model;
        model.PanelOpening();
        var oldContext = script.Context;
        script.Key = "vu-****bbbb";
        model.PanelOpening();
        Assert.NotEqual(oldContext, script.Context);
        var query = new UsageQuery.Days(7);
        backend.Publish(new BackendEvent.ShortcutReady(new(oldContext, Usage: new(query,
            Typed(UsageJson(now, 123), b => b.FetchUsageAsync(query))))));
        backend.Publish(new BackendEvent.ShortcutReady(new(oldContext, Activity: new(query, new([], []),
            new(72, 144, [], 2, now.AddDays(-10))))));
        script.Usage = _ => Task.FromException<System.Text.Json.JsonElement>(new BackendException(new("backend", "读取失败")));
        model.SelectPeriod(new UsageRange(Period.SevenDays));
        Assert.Equal(FiguresState.Unavailable, model.Figures(now).State);
        Assert.Null(model.Activity().Report);
    }

    /// <summary>
    /// Scripted bucket reads for the shell: opening reports an event,
    /// selecting a period returns its result, and identical pending reads share it.
    /// </summary>
    private sealed class Script
    {
        public string Key = "vu-****aaaa";
        public long Context;
        public bool DeferOpenResult;
        public Func<string, Task<System.Text.Json.JsonElement>>? Usage;
        public Task<System.Text.Json.JsonElement>? Status;
        /// <summary>Requests to the service, by query.</summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Reads = new();
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Commands = new();
        public readonly Dictionary<string, Task<System.Text.Json.JsonElement>> Pending = new();
        public (string Account, string Query, System.Text.Json.JsonElement Data, DateTimeOffset At)? Recent;
        public int TotalReads => Reads.Values.Sum();
    }

    private static System.Text.Json.JsonElement J(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string Bucket(DateTimeOffset start, double cost) =>
        $$"""{"source":"codex","model":"gpt","project":"p","hostname":"h","bucketStart":"{{start.ToUniversalTime():yyyy-MM-dd'T'HH:mm:ss'Z'}}","inputTokens":10,"outputTokens":5,"cachedInputTokens":5,"reasoningOutputTokens":0,"totalTokens":20,"estimatedCost":{{cost}}}""";

    private static System.Text.Json.JsonElement UsageJson(DateTimeOffset start, double cost) =>
        J($$"""{"buckets":[{{Bucket(start, cost)}}],"hasAnyData":true}""");

    private static Task<System.Text.Json.JsonElement> Usage(DateTimeOffset start, double cost) => Task.FromResult(UsageJson(start, cost));

    private static System.Text.Json.JsonElement Snapshot(string query, System.Text.Json.JsonElement data) =>
        J($$"""{"query":{{query}},"data":{{data.GetRawText()}}}""");

    /// <summary>A typed snapshot or error read through a throwaway fake (the wire format is the backend's own).</summary>
    private static T Typed<T>(System.Text.Json.JsonElement element, Func<FakeBackend, Task<T>> read)
    {
        using var parser = new FakeBackend(new SynchronizationContext());
        parser.Respond = (_, _) => Task.FromResult(element);
        return read(parser).GetAwaiter().GetResult();
    }

    private static (AppModel Model, FakeBackend Backend) Start(Script script, Func<DateTimeOffset> clock, bool autostart = false, bool classic = false)
    {
        ShellLog.UseDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vu-app-tests"));
        SynchronizationContext.SetSynchronizationContext(new Inline());
        var backend = new FakeBackend(SynchronizationContext.Current);
        backend.Respond = (name, args) =>
        {
            script.Commands.AddOrUpdate(name, 1, (_, n) => n + 1);
            if (args.TryGetProperty("context", out var context)) script.Context = context.GetInt64();
            return name switch
            {
                "get_app_status" => script.Status ?? Task.FromResult(Status(script.Key)),
                "get_settings" => Task.FromResult(J("""{"showCostInTray":true,"showTokensInTray":false,"codexRateLimitEnabled":true,"claudeRateLimitEnabled":false,"selectedQuotaProductIds":["codex"],"quotaProductOrder":["codex"],"quotaSelectedTabId":null,"quotaSelectionInitialized":true,"zCodeQuotaRegion":"bigModel","egressMode":"auto"}""")),
                "get_cached_rate_limits" => Task.FromResult(J("""{"snapshots":[],"refreshing":false,"providers":[]}""")),
                "get_sync_state" => Task.FromResult(J("""{"status":"idle"}""")),
                "get_quota_products" => Task.FromResult(J("[]")),
                "cached_usage" => Task.FromResult(script.Recent is { } r && r.Account == script.Key ? Snapshot(r.Query, r.Data) : J("null")),
                "panel_opened" when script.DeferOpenResult => Task.FromResult(J("null")),
                "panel_opened" => Opened(script, backend, args.GetProperty("query").GetRawText(), clock),
                "select_period" => Selected(args.GetProperty("query").GetRawText()),
                _ => Task.FromResult(J("null")),
            };
        };
        var model = new AppModel(backend, autostart, new StylePreference(classic)) { Clock = clock };
        model.StartAsync().GetAwaiter().GetResult();
        return (model, backend);

        Task<System.Text.Json.JsonElement> Selected(string query)
        {
            if (script.Pending.TryGetValue(query, out var pending) && !pending.IsCompleted) return pending;
            return script.Pending[query] = Read(script, backend, query, clock);
        }
    }

    private static System.Text.Json.JsonElement Status(string key, string server = "https://example.invalid", bool configured = true) =>
        J($$"""{"configured":{{(configured ? "true" : "false")}},"hostname":"h","apiUrl":"{{server}}","version":"0.8.0","isDev":false,"runtimeAvailable":true,"testDiagnosticsAvailable":false,"updatesAvailable":false,"apiKeyDisplay":"{{key}}"}""");

    private static Task<System.Text.Json.JsonElement> Opened(Script script, FakeBackend backend, string query, Func<DateTimeOffset> clock)
    {
        _ = Refresh();
        return Task.FromResult(J("null"));

        async Task Refresh()
        {
            try
            {
                await Read(script, backend, query, clock);
            }
            catch (BackendException)
            {
                var typed = Typed(Snapshot(query, J("""{"buckets":[],"hasAnyData":false}""")), b => b.CachedUsageAsync())!;
                backend.Publish(new BackendEvent.UsageFailed(new UsageError(typed.Query, "读取失败")));
            }
        }
    }

    private static async Task<System.Text.Json.JsonElement> Read(Script script, FakeBackend backend, string query, Func<DateTimeOffset> clock)
    {
        if (script.Recent is { } r && r.Account == script.Key && r.Query == query && clock() - r.At < TimeSpan.FromSeconds(60))
            return r.Data;
        script.Reads.AddOrUpdate(query, 1, (_, n) => n + 1);
        var data = await (script.Usage?.Invoke(query) ?? Task.FromResult(J("""{"buckets":[],"hasAnyData":false}""")));
        script.Recent = (script.Key, query, data, clock());
        backend.Publish(new BackendEvent.UsageChanged(Typed(Snapshot(query, data), b => b.CachedUsageAsync())!));
        return data;
    }

    private static DateTimeOffset Local(int day, int hour, int minute) =>
        new(new DateTime(2026, 11, day, hour, minute, 0), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, day, hour, minute, 0)));

    private static void WaitFor(Func<bool> done)
    {
        for (int i = 0; i < 200 && !done(); i++) Thread.Sleep(10);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LinkingReadsTheCurrentSelectionWhileSyncIsStillRunning(bool relink, bool classic)
    {
        var now = Local(29, 15, 42);
        var script = new Script { Status = Task.FromResult(Status("old", configured: relink)), DeferOpenResult = true };
        var (model, backend) = Start(script, () => now, classic: classic);
        using var close = model;
        model.Panel.Range = new UsageRange(Period.SevenDays);
        model.SetFilters(new UsageFilters(new[] { "codex" }, new[] { "gpt" }, new[] { "h" }));
        model.PanelOpening();
        var reads = new List<System.Text.Json.JsonElement>();
        backend.Respond = (name, args) =>
        {
            if (name == "start_device_link") return Task.FromResult(J("""{"userCode":"SAMPLE"}"""));
            if (name == "get_app_status") return Task.FromResult(Status(relink ? "old" : "new"));
            if (name != "select_period") throw new InvalidOperationException(name);
            reads.Add(args);
            return Usage(now, 7);
        };
        await model.StartLinkAsync();
        backend.Publish(new BackendEvent.SyncChanged(new SyncState("syncing")));
        backend.Publish(new BackendEvent.DeviceLink(new DeviceLinkState("success")));
        backend.Publish(new BackendEvent.DeviceLink(new DeviceLinkState("success")));

        var request = Assert.Single(reads);
        Assert.Equal(7, request.GetProperty("query").GetProperty("days").GetInt32());
        Assert.Equal(classic, request.TryGetProperty("classic", out var style) && style.GetBoolean());
        var filters = request.GetProperty("filters");
        var sources = filters.GetProperty("sources").EnumerateArray();
        if (classic) Assert.Empty(sources);
        else Assert.Equal("codex", Assert.Single(sources).GetString());
        var hosts = filters.GetProperty("hostnames").EnumerateArray();
        if (relink && !classic) Assert.Equal("h", Assert.Single(hosts).GetString());
        else Assert.Empty(hosts);
        Assert.Equal("syncing", model.Sync.Status);
        if (classic) Assert.Equal(7, model.ClassicFigures().Total.Cost);
        else
        {
            Assert.Equal(FiguresState.Current, model.Figures(now).State);
            Assert.Equal(7, model.Figures(now).Snapshot!.Total.Cost);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TrayUsesStartupBucketsFromCacheOrEventAndFollowsTheSettings(bool alreadyCached)
    {
        var now = Local(29, 15, 42);
        var script = new Script();
        const string query = """{"kind":"days","days":1}""";
        var data = J($$"""{"buckets":[{{Bucket(Local(28, 23, 0), 99)}},{{Bucket(Local(29, 9, 0), 7.5)}}],"hasAnyData":true}""");
        if (alreadyCached) script.Recent = (script.Key, query, data, now);
        var (model, backend) = Start(script, () => now, autostart: true);
        using var close = model;
        if (!alreadyCached)
        {
            // Rust can announce syncing before its worker passes the proxy wait.
            backend.Publish(new BackendEvent.SyncChanged(new SyncState("syncing")));
            Assert.Equal(AppIdentity.Product, model.TrayTooltip());
            backend.Publish(new BackendEvent.UsageChanged(Typed(Snapshot(query, data), b => b.CachedUsageAsync())!));
            Assert.EndsWith("同步中…", model.TrayTooltip());
            backend.Publish(new BackendEvent.SyncChanged(new SyncState("idle")));
        }
        Assert.Equal(AppIdentity.Product + " · $7.50", model.TrayTooltip());
        var settings = model.Settings!;
        backend.Publish(new BackendEvent.SettingsChanged(settings with { ShowCostInTray = false, ShowTokensInTray = true }));
        Assert.Equal(AppIdentity.Product + " · 20 tokens", model.TrayTooltip());
        backend.Publish(new BackendEvent.SettingsChanged(settings with { ShowTokensInTray = true }));
        Assert.Equal(AppIdentity.Product + " · $7.50 · 20 tokens", model.TrayTooltip());
        backend.Publish(new BackendEvent.SettingsChanged(settings with { ShowCostInTray = false }));
        backend.Publish(new BackendEvent.SyncChanged(new SyncState("syncing")));
        Assert.Equal(AppIdentity.Product + " · 同步中…", model.TrayTooltip());
        backend.Publish(new BackendEvent.SyncChanged(new SyncState("error", "同步失败：网络超时")));
        Assert.EndsWith("同步失败：网络超时", model.TrayTooltip());
        backend.Publish(new BackendEvent.SyncChanged(new SyncState("success", null, (ulong)now.AddMinutes(-3).ToUnixTimeMilliseconds())));
        Assert.EndsWith("上次同步 3 分钟前", model.TrayTooltip());
        Assert.False(script.Commands.ContainsKey("panel_opened"));
        Assert.False(script.Commands.ContainsKey("fetch_usage"));
        Assert.Equal(0, script.TotalReads);

        backend.Publish(new BackendEvent.SettingsChanged(settings));
        model.SetFilters(new UsageFilters(sources: ["cursor"]));
        script.Usage = _ => Usage(Local(28, 12, 0), 19);
        model.SelectPeriod(new UsageRange(Period.SevenDays));
        Assert.Equal(0, model.Figures(now).Snapshot!.Total.Cost);
        Assert.Contains("$19.00", model.TrayTooltip());
        backend.Publish(new BackendEvent.UsageChanged(Typed(Snapshot("""{"kind":"days","days":7}""",
            UsageJson(Local(28, 12, 0), 23)), b => b.CachedUsageAsync())!));
        Assert.Contains("$23.00", model.TrayTooltip());
    }

    [Fact]
    public void TrayCountsTheNewDayFromTheExistingSyncReadWhileThePanelStaysHidden()
    {
        var now = Local(28, 23, 50);
        var script = new Script { Usage = _ => Usage(Local(28, 22, 0), 30) };
        var (model, backend) = Start(script, () => now);
        using var close = model;
        model.PanelOpening();
        Assert.Contains("$30.00", model.TrayTooltip());
        var lastQuery = script.Recent!.Value.Query;
        now = Local(29, 1, 20);
        Assert.DoesNotContain("$30.00", model.TrayTooltip());
        var data = J($$"""{"buckets":[{{Bucket(Local(28, 22, 0), 30)}},{{Bucket(Local(29, 1, 0), 4)}}],"hasAnyData":true}""");
        backend.Publish(new BackendEvent.UsageChanged(Typed(Snapshot(lastQuery, data), b => b.CachedUsageAsync())!));
        Assert.Equal(AppIdentity.Product + " · $4.00", model.TrayTooltip());
        Assert.Equal(1, script.TotalReads);
    }

    [Theory]
    [InlineData(Period.Today)]
    [InlineData(Period.RollingDay)]
    public void PastMidnightTheOpenPanelReadsTheNewDay(Period period)
    {
        var now = Local(28, 23, 50);
        var script = new Script();
        script.Usage = _ => now.Day == 28 ? Usage(Local(28, 23, 0), 7.5) : Usage(Local(29, 0, 0), 2.5);
        var (model, backend) = Start(script, () => now);
        using var _ = backend;
        model.Panel.Range = new UsageRange(period);
        model.PanelOpening();
        var before = model.Figures(now);
        Assert.Equal(FiguresState.Current, before.State);
        Assert.Equal(7.5, before.Snapshot!.Total.Cost);

        // Past midnight, before the panel's clock ticks: not today's figures, and no 「$0 暂无数据」.
        now = Local(29, 0, 5);
        var after = model.Figures(now);
        Assert.Equal(FiguresState.Loading, after.State);
        Assert.Null(after.Snapshot);

        // The tick reads the period again, once, and the new day's figures show.
        model.PanelClockTick();
        model.PanelClockTick();
        var newDay = model.Figures(now);
        Assert.Equal(FiguresState.Current, newDay.State);
        Assert.Equal(2.5, newDay.Snapshot!.Total.Cost);
        Assert.Equal(2, script.TotalReads);
    }

    [Fact]
    public void AnotherAccountNeverShowsThePreviousFigures()
    {
        var now = Local(29, 15, 42);
        var script = new Script();
        script.Usage = _ => Usage(Local(29, 14, 0), 9);
        var (model, backend) = Start(script, () => now);
        using var _ = backend;
        model.PanelOpening();
        Assert.Equal(FiguresState.Current, model.Figures(now).State);
        model.SetFilters(new UsageFilters(["codex"], null, ["h"]));

        // The CLI links another account through the shared config; its first read fails.
        script.Key = "vu-****bbbb";
        script.Usage = _ => Task.FromException<System.Text.Json.JsonElement>(new BackendException(new("backend", "读取失败")));
        model.PanelOpening();
        var figures = model.Figures(now);
        Assert.Equal(FiguresState.Unavailable, figures.State);
        Assert.Null(figures.Snapshot);
        // The previous account's machines leave the filter; the tool stays.
        Assert.Empty(model.Panel.Filters.Hostnames);
        Assert.Equal(["codex"], model.Panel.Filters.Sources);
    }

    [Fact]
    public void ActivityUsesOnlyTheSelectedPeriodAndEffectiveToolsAndTerminals()
    {
        var now = Local(29, 15, 42);
        var script = new Script();
        var (model, backend) = Start(script, () => now);
        using var _ = backend;
        model.PanelOpening();
        var query = model.SelectionQuery;
        var data = new ActivityData(37, 74, [new(now, 37, 74)], 2, now.AddDays(-1));
        void Report(ActivityFilters filters, ActivityData? result) =>
            backend.Publish(new BackendEvent.ActivityChanged(new(query, filters, result)));

        Report(new([], []), data);
        Assert.Equal(37, model.Activity().Report?.Summary?.ActiveSeconds);
        model.SetFilters(new(models: ["gpt"]));
        Assert.False(script.Commands.ContainsKey("change_filters"));
        Assert.Equal(74, model.Activity().Report?.Summary?.WorkSeconds);
        model.SetFilters(new(["codex"], ["gpt"], ["machine"]));
        Assert.Equal(1, script.Commands["change_filters"]);
        Assert.True(model.Activity().Loading);
        Report(new([], []), data);
        Assert.Null(model.Activity().Report);
        Report(new(["codex"], ["machine"]), null);
        Assert.False(model.Activity().Loading);
        Assert.Null(model.Activity().Report);
        Assert.Equal(FiguresState.Current, model.Figures(now).State);
    }

    [Fact]
    public void TheAccountIsCheckedBeforeAnyFiguresShow()
    {
        var now = Local(29, 15, 42);
        var script = new Script();
        script.Usage = _ => Usage(Local(29, 14, 0), 9);
        var (model, backend) = Start(script, () => now);
        using var _ = backend;
        model.PanelOpening();
        Assert.Equal(FiguresState.Current, model.Figures(now).State);

        // The next open draws while get_app_status is still on its way: loading blocks, not the figures of before.
        var status = new TaskCompletionSource<System.Text.Json.JsonElement>();
        script.Status = status.Task;
        script.Key = "vu-****bbbb";
        script.Usage = _ => Usage(Local(29, 14, 0), 4);
        model.PanelOpening();
        Assert.Equal(FiguresState.Loading, model.Figures(now).State);
        int changes = 0;
        model.Changed += () => Interlocked.Increment(ref changes);
        status.SetResult(Status(script.Key));
        // The check's answer redraws, then the new account's figures arrive.
        WaitFor(() => Volatile.Read(ref changes) >= 2);
        var figures = model.Figures(now);
        Assert.Equal(FiguresState.Current, figures.State);
        Assert.Equal(4, figures.Snapshot!.Total.Cost);
    }

    [Fact]
    public void AnOpenAsksTheServiceOnceEvenWhenItFails()
    {
        var now = Local(29, 15, 42);
        var script = new Script();
        script.Usage = _ => Task.FromException<System.Text.Json.JsonElement>(new BackendException(new("backend", "读取失败")));
        var (model, backend) = Start(script, () => now);
        using var _ = backend;
        model.PanelOpening();
        Assert.Equal(FiguresState.Unavailable, model.Figures(now).State);
        Assert.Equal(1, script.TotalReads);
        Assert.False(script.Commands.ContainsKey("fetch_usage"));
    }

    [Fact]
    public void AResultTheBackendReusesWithoutAnEventStillShows()
    {
        var now = Local(29, 15, 42);
        var script = new Script();
        script.Usage = _ => Usage(Local(29, 14, 0), 9);
        var (model, backend) = Start(script, () => now);
        using var _ = backend;
        model.PanelOpening();
        Assert.Equal(FiguresState.Current, model.Figures(now).State);

        // Another account, which the backend read a moment ago (the panel never saw it): the open reuses it.
        script.Key = "vu-****bbbb";
        script.Recent = (script.Key, script.Recent!.Value.Query, UsageJson(Local(29, 14, 0), 6), now);
        int reads = script.TotalReads;
        model.PanelOpening();
        var figures = model.Figures(now);
        Assert.Equal(FiguresState.Current, figures.State);
        Assert.Equal(6, figures.Snapshot!.Total.Cost);
        Assert.Equal(reads, script.TotalReads);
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
        WaitFor(() => model.Figures(now).State == FiguresState.Current);
        Assert.Equal(FiguresState.Current, model.Figures(now).State);
        Assert.Equal(1, script.Reads.Where(r => r.Key.Contains("\"days\":7")).Sum(r => r.Value));
    }

    [Fact]
    public void APeriodAnsweredLateNeverReplacesTheSelectedOne()
    {
        var now = Local(29, 15, 42);
        var script = new Script();
        var seven = new TaskCompletionSource<System.Text.Json.JsonElement>();
        var thirty = new TaskCompletionSource<System.Text.Json.JsonElement>();
        script.Usage = query => query.Contains("\"days\":7") ? seven.Task : query.Contains("\"days\":30") ? thirty.Task
            : Task.FromResult(J("""{"buckets":[],"hasAnyData":false}"""));
        var (model, backend) = Start(script, () => now);
        using var _ = backend;
        int changes = 0;
        model.Changed += () => Interlocked.Increment(ref changes);
        model.SelectPeriod(new UsageRange(Period.SevenDays));
        model.SelectPeriod(new UsageRange(Period.ThirtyDays));
        model.SelectPeriod(new UsageRange(Period.SevenDays));

        // 7D answers first, 30D after; each read's event and its command's answer both arrive.
        int before = Volatile.Read(ref changes);
        seven.SetResult(J($$"""{"buckets":[{{Bucket(Local(28, 0, 0), 3)}}],"hasAnyData":true}"""));
        WaitFor(() => Volatile.Read(ref changes) >= before + 2);
        Assert.Equal(3, model.Figures(now).Snapshot!.Total.Cost);
        before = Volatile.Read(ref changes);
        thirty.SetResult(J($$"""{"buckets":[{{Bucket(Local(10, 0, 0), 30)}}],"hasAnyData":true}"""));
        WaitFor(() => Volatile.Read(ref changes) >= before + 2);
        var figures = model.Figures(now);
        Assert.Equal(FiguresState.Current, figures.State);
        Assert.Equal(3, figures.Snapshot!.Total.Cost);

        // 30D's own result is kept for it.
        model.SelectPeriod(new UsageRange(Period.ThirtyDays));
        Assert.Equal(30, model.Figures(now).Snapshot!.Total.Cost);
    }
}
