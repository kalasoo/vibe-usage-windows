using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using VibeUsage.Backend;
using VibeUsage.Display;

namespace VibeUsage.App.State;

/// <summary>Which made-up usage a scene answers with (Mac <c>RecentUsageFixtures</c> and <c>PanelUsage</c>).</summary>
public enum DemoUsageSet
{
    /// <summary>The 134 renders: today 9:00–15:00 ($41.20, 65.5M), every range, three tools, models in three families.</summary>
    Recent,
    /// <summary>135a: Claude Code, Codex, Cursor on two Macs.</summary>
    Today,
    /// <summary>135b: seven days, Codex 104M.</summary>
    Week,
    /// <summary>135e: the top model id has no display name.</summary>
    LongNames,
    /// <summary>Fifteen models on seven tools and four Macs.</summary>
    Many,
    /// <summary>A period without usage.</summary>
    None,
    /// <summary>Today's split with the costs scaled to <see cref="DemoScene.Spend"/>.</summary>
    Spend,
}

/// <summary>
/// The usage and active time behind the scenes, ported from the Mac panel
/// renderer's fixtures so both renders show the same curves and figures.
/// The clock is fixed at today 15:42 local time, as on the Mac.
/// </summary>
public sealed class DemoUsage(DemoScene scene, DateTimeOffset now, TimeZoneInfo zone)
{
    public static DateTimeOffset FixedNow(TimeZoneInfo zone)
    {
        var today = UsageRangeMidnight(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, zone).DateTime), zone);
        return today.AddHours(15).AddMinutes(42);
    }

    private static DateTimeOffset UsageRangeMidnight(DateOnly date, TimeZoneInfo zone) => new UsageRange(date, date).Bounds(DateTimeOffset.Now, zone).Start;

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);

    private DateTimeOffset Midnight(DateOnly date) => UsageRangeMidnight(date, zone);

    /// <summary>The scene's custom range: sixteen days ending nine days ago, or that one day.</summary>
    public UsageRange CustomRange(bool singleDay) =>
        singleDay ? new UsageRange(Today.AddDays(-9), Today.AddDays(-9)) : new UsageRange(Today.AddDays(-24), Today.AddDays(-9));

    // -- what a query asks for ---------------------------------------------------------------

    private enum Ask { Today, Days, Custom }

    private (Ask Kind, int Days, DateOnly From, DateOnly To) Read(UsageQuery query) => query switch
    {
        UsageQuery.From => (Ask.Today, 1, Today, Today),
        UsageQuery.Days d => (Ask.Days, (int)d.Count, Today.AddDays(1 - (int)d.Count), Today),
        UsageQuery.Custom c => (Ask.Custom, 0, LocalDate(c.FromIso), LocalDate(c.ToIso)),
        _ => (Ask.Today, 1, Today, Today),
    };

    private DateOnly LocalDate(string iso) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture), zone).DateTime);

    // -- 134: RecentUsageFixtures -----------------------------------------------------------

    private static readonly (string Source, string Model, string Host, double Share)[] Shares =
    [
        ("codex", "gpt-5.5", "Hogans-MacBook-Pro", 0.40),
        ("codex", "gpt-5.5", "mac-mini", 0.15),
        ("claude-code", "claude-opus-5-5", "Hogans-MacBook-Pro", 0.22),
        ("claude-code", "claude-sonnet-5-5", "Hogans-MacBook-Pro", 0.09),
        ("claude-code", "claude-haiku-5-5", "mac-mini", 0.04),
        ("cursor", "gemini-3.8-pro", "Hogans-MacBook-Pro", 0.10),
    ];
    private static readonly double[] TodayCost = [3.2, 6.6, 6.1, 0.4, 7.6, 9.4, 7.9];
    private static readonly double[] PeakAtMidnightCost = [134, 41, 8.2, 0, 0, 0, 0, 0, 3.6, 18, 36, 29, 12, 44, 57, 39];
    private static readonly int[] TodayActive = [1_500, 2_880, 2_400, 0, 1_800, 2_280, 660];
    private static readonly double[] DayCost = [0.6, 1.9, 1.4, 0.7, 1.8, 2.4, 2.9, 1.1, 0.2, 0, 0, 0, 0, 0, 0, 0, 0, 0.3, 5.6, 6.8, 0.9, 0.1, 0.4, 9.4, 8.0];
    private static readonly double[] WeekCost = [38, 58, 62, 22, 9, 60, 19];
    private static readonly double[] CustomDayCost = [0, 0, 0, 0, 0, 0, 0, 0, 0.6, 3.8, 5.2, 4.1, 0.3, 0.2, 4.6, 6.3, 5.8, 2.2, 0.4, 0, 1.8, 3.1, 0.9, 0];
    private static readonly double[] CustomCost = [8, 44, 52, 41, 47, 30, 6, 4, 49, 55, 38, 46, 33, 8, 5, 47, 57];

    private static readonly JsonObject RecentNames = Names(
        new() { ["codex"] = "Codex", ["claude-code"] = "Claude Code", ["cursor"] = "Cursor" },
        new()
        {
            ["gpt-5.5"] = "GPT-5.5", ["claude-opus-5-5"] = "Opus 5.5", ["claude-sonnet-5-5"] = "Sonnet 5.5",
            ["claude-haiku-5-5"] = "Haiku 5.5", ["gemini-3.8-pro"] = "Gemini 3.8 Pro",
        },
        new()
        {
            ["gpt-5.5"] = "gpt", ["claude-opus-5-5"] = "claude", ["claude-sonnet-5-5"] = "claude",
            ["claude-haiku-5-5"] = "claude", ["gemini-3.8-pro"] = "gemini",
        },
        [("claude", "Claude", "anthropic"), ("gpt", "GPT", "openai"), ("gemini", "Gemini", "google")]);

    /// <summary>Spend per slot start for a query; days use one value per day.</summary>
    private List<(DateTimeOffset Start, double Cost)> Costs(UsageQuery query)
    {
        var (kind, days, from, to) = Read(query);
        var today = Midnight(Today);
        switch (kind)
        {
            case Ask.Today when scene.PeakAtMidnight:
                return PeakAtMidnightCost.Select((c, i) => (today.AddHours(i), c)).ToList();
            case Ask.Today:
                return TodayCost.Select((c, i) => (today.AddHours(9 + i), c)).ToList();
            case Ask.Days when days == 1:
                var startHour = now.AddHours(-24);
                startHour = new DateTimeOffset(startHour.UtcTicks - startHour.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);
                return DayCost.Select((c, i) => (startHour.AddHours(i), c)).ToList();
            case Ask.Days when days == 7:
                return WeekCost.Select((c, i) => (Midnight(Today.AddDays(i - 6)), c)).ToList();
            case Ask.Days:
                return Enumerable.Range(0, days).Select(i =>
                {
                    double wave = 34 + 22 * Math.Sin(i / 2.3) + 12 * Math.Sin(i / 0.9);
                    return (Midnight(Today.AddDays(i - days + 1)), Math.Max(0, Math.Round(wave, MidpointRounding.AwayFromZero)));
                }).ToList();
            case Ask.Custom when from == to:
                return CustomDayCost.Select((c, i) => (Midnight(from).AddHours(i), c)).ToList();
            default:
                var list = new List<(DateTimeOffset, double)>();
                for (var (d, i) = (from, 0); d <= to; d = d.AddDays(1), i++) list.Add((Midnight(d), CustomCost[i % CustomCost.Length]));
                return list;
        }
    }

    private JsonArray RecentBuckets(UsageQuery query)
    {
        var buckets = new JsonArray();
        foreach (var (start, cost) in Costs(query))
        {
            if (cost <= 0) continue;
            foreach (var (source, model, host, share) in Shares)
            {
                double spend = cost * share;
                long total = (long)(spend * 1_590_000);
                long cached = (long)(total * 0.954);
                long input = (long)(total * 0.032);
                buckets.Add((JsonNode)Bucket(source, model, host, start, input, total - cached - input, cached, 0, 0, total, spend));
            }
        }
        return buckets;
    }

    /// <summary>Server-side active time (Mac fixture): explicit for today, about four minutes per dollar elsewhere, AI work 1.4×.</summary>
    public ActivityState Activity(UsageRange range, UsageFilters effective)
    {
        if (scene.ActivityFails) return new(null, false);
        if (scene.ActivityLoadsForSubscription && effective.Sources.Count > 0) return new(null, true);
        if (scene.Usage != DemoUsageSet.Recent) return new(null, false);
        var query = UsageQueries.For(range, now, zone);
        var first = now.AddDays(-200);
        var periods = new List<ActivityPeriod>();
        if (!scene.EmptyUsage)
        {
            var slots = Costs(query);
            bool today = query is UsageQuery.From;
            for (int i = 0; i < slots.Count; i++)
            {
                var (start, cost) = slots[i];
                long active = today && scene.PeakAtMidnight ? Math.Min(3_600, (long)(cost * 26))
                    : today ? TodayActive[i]
                    : range.Hourly ? Math.Min(3_600, (long)(cost * 300))
                    : (long)(cost * 256);
                if (active > 0) periods.Add(new(start, active, (long)(active * 1.4)));
            }
        }
        long activeSum = periods.Sum(p => p.ActiveSeconds), workSum = periods.Sum(p => p.WorkSeconds);
        var totals = new ActivityTime(activeSum, workSum, activeSum > 0 ? 1.4 : null);
        return new(new ActivityReport(totals, periods, first, range.Bounds(now, zone).Start, range.Hourly, zone), false);
    }

    // -- 135: PanelUsage --------------------------------------------------------------------

    private sealed record Line(string Source, string Model, string Host, double Millions, double Cost);

    private static Line[] TodayLines(string opus) =>
    [
        new("claude-code", opus, "MacBook-Pro", 30.9, 24.10),
        new("claude-code", "claude-sonnet-5-5", "MacBook-Pro", 3.6, 1.60),
        new("claude-code", "claude-haiku-5-5", "MacBook-Pro", 3.0, 0.85),
        new("codex", "gpt-6.2-sol", "MacBook-Pro", 16.2, 9.80),
        new("cursor", "claude-sonnet-5-5", "Mac-Studio", 7.8, 3.50),
        new("cursor", "claude-haiku-5-5", "Mac-Studio", 0.9, 0.25),
        new("cursor", "gemini-3.5-pro", "Mac-Studio", 2.2, 0.80),
        new("claude-code", "gpt-6-luna", "Mac-Studio", 0.9, 0.30),
    ];

    private Line[] Lines => scene.Usage switch
    {
        DemoUsageSet.Today => TodayLines("claude-opus-5-5"),
        DemoUsageSet.LongNames => TodayLines("claude-opus-5-5-20260514-thinking"),
        DemoUsageSet.Week =>
        [
            new("codex", "gpt-6.2-sol", "MacBook-Pro", 60.0, 36.80),
            new("codex", "gpt-6.2-sol", "Mac-Studio", 11.8, 7.20),
            new("codex", "gpt-6.2-astra", "MacBook-Pro", 13.9, 8.50),
            new("codex", "gpt-6.2-astra", "Mac-Studio", 11.0, 6.80),
            new("codex", "gpt-6-luna", "MacBook-Pro", 7.3, 4.80),
            new("claude-code", "claude-opus-5-5", "MacBook-Pro", 182.4, 141.30),
            new("claude-code", "claude-sonnet-5-5", "Mac-Studio", 40.2, 18.60),
            new("cursor", "gemini-3.5-pro", "MacBook-Pro", 21.6, 7.90),
        ],
        DemoUsageSet.Many => ManyLines(),
        DemoUsageSet.Spend => TodayLines("claude-opus-5-5").Select(l => l with { Cost = l.Cost * scene.Spend / 41.20 }).ToArray(),
        _ => [],
    };

    private static Line[] ManyLines()
    {
        string[] models =
        [
            "claude-opus-5-5", "gpt-6.2-sol", "claude-sonnet-5-5", "claude-haiku-5-5", "gemini-3.5-pro", "gpt-6-luna",
            "gpt-6.2-astra", "kimi-k3", "glm-5.1", "grok-5-code", "deepseek-v4", "qwen4-coder", "gemini-3.5-flash",
            "minimax-m3", "mistral-devstral-3",
        ];
        string[] sources = ["claude-code", "codex", "cursor", "opencode", "kimi-code", "zcode", "grok"];
        string[] hosts = ["MacBook-Pro", "Mac-Studio", "Mac-mini", "build-server-shanghai-02.internal"];
        return models.Select((m, i) =>
        {
            double millions = 40.0 / (i + 1) + 0.4;
            return new Line(sources[i % sources.Length], m, hosts[i % hosts.Length], millions, millions * 0.6);
        }).ToArray();
    }

    private static readonly JsonObject PanelNames = Names(
        new()
        {
            ["claude-code"] = "Claude Code", ["codex"] = "Codex", ["cursor"] = "Cursor", ["opencode"] = "OpenCode",
            ["kimi-code"] = "Kimi Code", ["zcode"] = "ZCode", ["grok"] = "Grok",
        },
        new()
        {
            ["claude-opus-5-5"] = "Claude Opus 5.5", ["claude-sonnet-5-5"] = "Claude Sonnet 5.5", ["claude-haiku-5-5"] = "Claude Haiku 5.5",
            ["gpt-6.2-sol"] = "GPT-6.2 Sol", ["gpt-6.2-astra"] = "GPT-6.2 Astra", ["gpt-6-luna"] = "GPT-6 Luna",
            ["gemini-3.5-pro"] = "Gemini 3.5 Pro", ["gemini-3.5-flash"] = "Gemini 3.5 Flash", ["kimi-k3"] = "Kimi K3",
            ["glm-5.1"] = "GLM-5.1", ["grok-5-code"] = "Grok 5 Code", ["deepseek-v4"] = "DeepSeek V4",
            ["qwen4-coder"] = "Qwen4 Coder", ["minimax-m3"] = "MiniMax M3", ["mistral-devstral-3"] = "Devstral 3",
        },
        new(), []);

    /// <summary>Hourly ranges: the last six hours; daily ones: each local midnight of the period.</summary>
    private List<DateTimeOffset> BucketStarts(UsageQuery query)
    {
        var (kind, days, from, to) = Read(query);
        bool hourly = kind == Ask.Today || kind == Ask.Days && days == 1 || kind == Ask.Custom && from == to;
        if (hourly)
        {
            var first = kind == Ask.Days ? now.AddHours(-24) : Midnight(from);
            var hour = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);
            return Enumerable.Range(0, 6).Reverse().Select(i => hour.AddHours(-i)).Where(h => h >= first.AddTicks(-(first.UtcTicks % TimeSpan.TicksPerHour))).ToList();
        }
        var list = new List<DateTimeOffset>();
        for (var d = from; d <= to; d = d.AddDays(1)) list.Add(Midnight(d));
        return list;
    }

    private JsonArray PanelBuckets(UsageQuery query)
    {
        var starts = BucketStarts(query);
        var buckets = new JsonArray();
        foreach (var line in Lines)
        {
            var weights = starts.Select((_, i) => 1.0 + (i * 7 + line.Model.Length) % 5).ToArray();
            double sum = weights.Sum();
            for (int i = 0; i < starts.Count; i++)
            {
                double share = weights[i] / sum;
                long total = (long)Math.Round(line.Millions * 1_000_000 * share, MidpointRounding.AwayFromZero);
                long cached = (long)Math.Round(total * 0.9496, MidpointRounding.AwayFromZero);
                long input = (long)Math.Round(total * 0.0397, MidpointRounding.AwayFromZero);
                long output = total - cached - input;
                long cacheWrite = input / 4, reasoning = output / 5;
                buckets.Add((JsonNode)Bucket(line.Source, line.Model, line.Host, starts[i], input - cacheWrite, output - reasoning,
                    cached, reasoning, cacheWrite, total, line.Cost * share));
            }
        }
        return buckets;
    }

    // -- the answer ---------------------------------------------------------------------------

    /// <summary>The backend's answer to a usage read for this scene.</summary>
    public JsonObject Response(UsageQuery query)
    {
        bool recent = scene.Usage == DemoUsageSet.Recent;
        var buckets = scene.EmptyUsage ? new JsonArray() : recent ? RecentBuckets(query) : PanelBuckets(query);
        return new JsonObject
        {
            ["buckets"] = buckets,
            ["hasAnyData"] = recent || buckets.Count > 0,
            ["names"] = (recent ? RecentNames : PanelNames).DeepClone(),
        };
    }

    private static JsonObject Bucket(string source, string model, string host, DateTimeOffset start, long input, long output,
        long cached, long reasoning, long cacheWrite, long total, double cost) => new()
    {
        ["source"] = source,
        ["model"] = model,
        ["project"] = "vibe-usage",
        ["hostname"] = host,
        ["bucketStart"] = start.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["inputTokens"] = input,
        ["outputTokens"] = output,
        ["cachedInputTokens"] = cached,
        ["reasoningOutputTokens"] = reasoning,
        ["cacheCreation5mTokens"] = cacheWrite,
        ["totalTokens"] = total,
        ["estimatedCost"] = cost,
    };

    private static JsonObject Names(Dictionary<string, string> sources, Dictionary<string, string> models,
        Dictionary<string, string> families, (string Key, string Label, string Provider)[] list)
    {
        static JsonObject Map(Dictionary<string, string> d)
        {
            var o = new JsonObject();
            foreach (var (k, v) in d) o[k] = v;
            return o;
        }
        return new JsonObject
        {
            ["sources"] = Map(sources),
            ["models"] = Map(models),
            ["modelFamilies"] = Map(families),
            ["families"] = new JsonArray(list.Select(f => (JsonNode)new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["provider"] = f.Provider }).ToArray()),
        };
    }
}
