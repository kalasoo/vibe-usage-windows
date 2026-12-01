using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VibeUsage.App.Shell;
using VibeUsage.App.State;
using VibeUsage.Backend;
using VibeUsage.Display;
using Xunit;

namespace VibeUsage.App.Tests;

public sealed class InterfaceStyleTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private StylePreference Launch() => new(root, Path.Combine(root, "local"));
    public void Dispose() => Directory.Delete(root, recursive: true);
    private sealed class Inline : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => callback(state);
    }

    [Fact]
    public void FirstLaunchPrecedesBackendSettingsAndRemainsModernOnRestart()
    {
        var first = Launch();
        Assert.Equal(InterfaceStyle.Modern, first.Style);
        File.WriteAllText(Path.Combine(root, "settings.json"), "{}");
        var again = Launch();
        Assert.Equal(InterfaceStyle.Modern, again.Style);
        Assert.False(again.SwitchBack || again.Invite);
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("window-size.json")]
    [InlineData("sync-history.json")]
    [InlineData("local/EBWebView")]
    public void LegacyMarkersOnlyInviteReleaseUsers(string marker)
    {
        if (marker.Contains('/')) Directory.CreateDirectory(Path.Combine(root, marker));
        else File.WriteAllText(Path.Combine(root, marker), "{}");
        var first = Launch();
#if EXTERNAL_TEST
        Assert.Equal(InterfaceStyle.Modern, first.Style);
        Assert.False(first.Invite || first.SwitchBack);
        first.Select(InterfaceStyle.Classic);
        var again = Launch();
        Assert.Equal(InterfaceStyle.Classic, again.Style);
        Assert.False(again.Invite || again.SwitchBack);
#else
        Assert.Equal(InterfaceStyle.Classic, first.Style);
        first.Select(InterfaceStyle.Classic);
        Assert.True(Launch().Invite);
        Launch().TryModern();
        // The old app reserializes only settings it understands.
        File.WriteAllText(Path.Combine(root, "settings.json"), """{"showTokensInTray":false}""");
        var modern = Launch();
        Assert.Equal(InterfaceStyle.Modern, modern.Style);
        Assert.False(modern.Invite);
        Assert.True(modern.SwitchBack);
        modern.Dismiss();
        Assert.False(Launch().SwitchBack);
        Launch().Select(InterfaceStyle.Classic);
        Assert.False(Launch().Invite);
        Assert.Equal(InterfaceStyle.Classic, Launch().Style);
#endif
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NotNowAndSwitchingInGeneralSettingsEndTheInvitation(bool inSettings)
    {
        File.WriteAllText(Path.Combine(root, "interface-style.txt"), "Invite");
        if (inSettings) Launch().Select(InterfaceStyle.Modern); else Launch().Dismiss();
        var state = Launch();
        Assert.False(state.SwitchBack || state.Invite);
        Assert.Equal(inSettings ? InterfaceStyle.Modern : InterfaceStyle.Classic, state.Style);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VisiblePanelReadsOnOpenAndPeriodChangeButNotOnMinuteTicks(bool classic)
    {
        ShellLog.UseDirectory(Path.Combine(Path.GetTempPath(), "vu-app-tests"));
        var backend = DemoBackend.Create(new DemoScenario("classic"), new Inline());
        var respond = backend.Respond!;
        var calls = new List<(string Name, bool Classic)>();
        backend.Respond = (name, args) =>
        {
            calls.Add((name, args.TryGetProperty("classic", out var flag) && flag.GetBoolean()));
            return respond(name, args);
        };
        using var app = new AppModel(backend, style: new(classic));
        await app.StartAsync();
        var now = new DateTimeOffset(app.Now.LocalDateTime.Date.AddHours(12));
        app.Clock = () => now;
        app.PanelOpening();
        Assert.Contains(("panel_opened", classic), calls);
        calls.Clear();
        for (int tick = 0; tick < 10; tick++)
        {
            now = now.AddSeconds(30);
            app.PanelClockTick();
        }
        Assert.Empty(calls);
        app.SelectPeriod(new(Period.SevenDays));
        Assert.Equal(("select_period", classic), Assert.Single(calls));
    }

    [Fact]
    public async Task SessionWithoutOffsetSharesItsUtcBucketUnderALocalCalendar()
    {
        ShellLog.UseDirectory(Path.Combine(Path.GetTempPath(), "vu-app-tests"));
        var backend = DemoBackend.Create(new DemoScenario("classic"), new Inline());
        using var app = new AppModel(backend, style: new(true));
        await app.StartAsync();
        var snapshot = (await backend.CachedUsageAsync())!;
        var session = snapshot.Data.Sessions![0] with { FirstMessageAt = "2026-11-27 20:00:00" };
        backend.Publish(new BackendEvent.UsageChanged(snapshot with { Data = snapshot.Data with { Sessions = new[] { session } } }));

        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("th-TH");
            var bar = Assert.Single(app.ClassicFigures().Bars, b => b.Amount.TotalTokens == 65500);
            Assert.Equal(session.ActiveSeconds, bar.Seconds);
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    [Fact]
    public async Task ScreenshotSceneUsesClassicPeriodAndBothProjectDimensionsFromTheWire()
    {
        ShellLog.UseDirectory(Path.Combine(Path.GetTempPath(), "vu-app-tests"));
        using var app = new AppModel(DemoBackend.Create(new DemoScenario("classic"), new Inline()), style: new(true));
        await app.StartAsync();
        Assert.Equal(Period.RollingDay, app.Panel.Range.Period);
        Assert.True(app.ClassicHasData);
        Assert.Equal(909500, app.ClassicFigures().Total.TotalTokens);
        app.ClassicFilters[ClassicDimension.Project].Add("Atlas");
        var filtered = app.ClassicFigures();
        Assert.Equal(332500, filtered.Total.TotalTokens);
        Assert.Equal(2400, filtered.ActiveSeconds);
        Assert.Equal("Atlas", Assert.Single(filtered.Slices(ClassicDimension.Project)).Label);
    }

    [Fact]
    public async Task SwitchingStylesSharesUsageFiltersAndRestoresTheClassicProject()
    {
        ShellLog.UseDirectory(Path.Combine(Path.GetTempPath(), "vu-app-tests"));
        using var backend = DemoBackend.Create(new DemoScenario("classic"), new Inline());
        var respond = backend.Respond!;
        JsonElement lastSelection = default;
        backend.Respond = (name, args) =>
        {
            if (name == "select_period") lastSelection = args;
            return respond(name, args);
        };
        File.WriteAllText(Path.Combine(root, "interface-style.txt"), "Invite");
        using var app = new AppModel(backend, style: Launch());
        await app.StartAsync();
        app.SelectPeriod(new(Period.SevenDays));
        app.ClassicFilters[ClassicDimension.Project].Add("Atlas");
        app.ClassicFilters[ClassicDimension.Tool].Add("claude-code");
        app.ClassicFilters[ClassicDimension.Terminal].Add("Laptop");
        app.ClassicFilters[ClassicDimension.Model].Add("Sonnet");

        app.ChangeStyle(s => s.TryModern());
        Assert.Equal(Period.Today, app.Panel.Range.Period);
        Assert.Equal("claude-code", Assert.Single(app.Panel.Filters.Sources));
        Assert.Equal("Laptop", Assert.Single(app.Panel.Filters.Hostnames));
        Assert.Equal("Sonnet", Assert.Single(app.Panel.Filters.Models));
        var activity = lastSelection.GetProperty("filters");
        Assert.Equal("claude-code", Assert.Single(activity.GetProperty("sources").EnumerateArray()).GetString());
        Assert.Equal("Laptop", Assert.Single(activity.GetProperty("hostnames").EnumerateArray()).GetString());

        app.SelectPeriod(new(Period.SevenDays));
        app.SetFilters(new(new[] { "codex" }, new[] { "GPT" }));
        Assert.Equal(319500, app.Figures(app.Now).Snapshot!.Total.TotalTokens);

        app.ChangeStyle(s => s.Select(InterfaceStyle.Classic));
        Assert.Equal(Period.RollingDay, app.Panel.Range.Period);
        var filtered = app.ClassicFigures();
        Assert.Equal(65500, filtered.Total.TotalTokens);
        Assert.Equal("Atlas", Assert.Single(filtered.Slices(ClassicDimension.Project)).Label);
        Assert.Equal("Codex CLI", Assert.Single(filtered.Slices(ClassicDimension.Tool)).Label);
        Assert.Equal("GPT", Assert.Single(filtered.Slices(ClassicDimension.Model)).Label);

        // Classic keeps the modern filters in memory but never sends them.
        app.SelectPeriod(new(Period.SevenDays));
        var sent = lastSelection.GetProperty("filters");
        Assert.True(sent.ValueKind is JsonValueKind.Null || sent.EnumerateObject().All(
            p => p.Value.ValueKind != JsonValueKind.Array || p.Value.GetArrayLength() == 0), sent.ToString());
    }
}
