using System.Globalization;

namespace VibeUsage.Display;

public enum ClassicDimension { Terminal, Tool, Model, Project }
public sealed record ClassicSession(DateTimeOffset Start, string Host, string Source, string Project, double Seconds);
public sealed record ClassicSlice(string Label, UsageAmount Amount);
public sealed record ClassicBar(DateTimeOffset Start, UsageAmount Amount, double Seconds);

// Like the frozen dashboard, each filter matches raw ids except for models,
// which match their server display name. Sessions have no model.
public sealed class ClassicFilters
{
    private readonly Dictionary<ClassicDimension, HashSet<string>> selections = [];
    public HashSet<string> this[ClassicDimension d] => selections.TryGetValue(d, out var set) ? set : selections[d] = [];
    public bool Active => selections.Values.Any(s => s.Count > 0);
    public void Clear() => selections.Clear();
    internal bool Includes(ClassicDimension d, string value) => this[d].Count == 0 || this[d].Contains(value);
}

public sealed class ClassicUsage
{
    public UsageAmount Total { get; }
    public double ActiveSeconds { get; }
    public bool Hourly { get; }
    public IReadOnlyList<ClassicBar> Bars { get; }
    private readonly Dictionary<ClassicDimension, Dictionary<string, UsageAmount>> groups = [];

    public static UsageAmount UnfilteredTotal(IEnumerable<UsageBucket> buckets, UsageRange range, DateTimeOffset now, TimeZoneInfo zone)
    {
        var start = range.Period == Period.Today ? range.Bounds(now, zone).Start : DateTimeOffset.MinValue;
        return buckets.Where(b => b.BucketStart >= start).Aggregate(default(UsageAmount), (total, b) => total + b.Amount);
    }

    public static string Value(ClassicDimension d, UsageBucket b, UsageNames? names) => d switch
    {
        ClassicDimension.Terminal => b.Hostname,
        ClassicDimension.Tool => b.Source,
        ClassicDimension.Model => names?.ModelName(b.Model) ?? b.Model,
        _ => b.Project,
    };

    public ClassicUsage(IReadOnlyList<UsageBucket> buckets, IEnumerable<ClassicSession> sessions, UsageNames? names,
        ClassicFilters filters, UsageRange range, DateTimeOffset now, TimeZoneInfo zone)
    {
        Hourly = range.Period is Period.Today or Period.RollingDay;
        var dimensions = Enum.GetValues<ClassicDimension>();
        foreach (var dimension in dimensions) groups[dimension] = [];
        var slots = new Dictionary<DateTimeOffset, ClassicBar>();
        var today = UsageRange.LocalDate(now, zone);
        var midnight = UsageRange.Midnight(today, zone);
        DateTimeOffset Key(DateTimeOffset time) => Hourly
            ? new DateTimeOffset(time.UtcTicks - time.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero)
            : UsageRange.Midnight(UsageRange.LocalDate(time, zone), zone);
        ClassicBar SlotAt(DateTimeOffset key) => slots.GetValueOrDefault(key) ?? new(key, default, 0);
        bool InRange(DateTimeOffset time) => range.Period != Period.Today || time >= midnight;

        foreach (var b in buckets)
        {
            if (!InRange(b.BucketStart) || dimensions.Any(d => !filters.Includes(d, Value(d, b, names)))) continue;
            var amount = b.Amount;
            Total += amount;
            foreach (var d in dimensions)
            {
                var label = Value(d, b, names);
                if (d == ClassicDimension.Tool) label = names?.ToolName(label) ?? label;
                if (label.Length == 0) label = "未知";
                groups[d][label] = groups[d].GetValueOrDefault(label) + amount;
            }
            var key = Key(b.BucketStart);
            var bar = SlotAt(key);
            slots[key] = bar with { Amount = bar.Amount + amount };
        }
        foreach (var s in sessions)
        {
            if (!InRange(s.Start) || !filters.Includes(ClassicDimension.Terminal, s.Host)
                || !filters.Includes(ClassicDimension.Tool, s.Source) || !filters.Includes(ClassicDimension.Project, s.Project)) continue;
            ActiveSeconds += s.Seconds;
            var key = Key(s.Start);
            var bar = SlotAt(key);
            slots[key] = bar with { Seconds = bar.Seconds + s.Seconds };
        }
        var bars = new List<ClassicBar>();
        if (Hourly)
        {
            var end = Key(now);
            var start = range.Period == Period.Today ? Key(midnight) : end.AddHours(slots.ContainsKey(end.AddHours(-24)) ? -24 : -23);
            for (var hour = start; hour <= end; hour = hour.AddHours(1)) bars.Add(SlotAt(hour));
        }
        else
        {
            var last = range.To ?? today;
            int count = range.Period switch { Period.SevenDays => 7, Period.ThirtyDays => 30, _ => 90 };
            var first = range.From ?? last.AddDays(1 - count);
            if (range.From == null && slots.ContainsKey(UsageRange.Midnight(first.AddDays(-1), zone))) first = first.AddDays(-1);
            for (var day = first; day <= last; day = day.AddDays(1)) bars.Add(SlotAt(UsageRange.Midnight(day, zone)));
        }
        Bars = bars;
    }

    public IReadOnlyList<ClassicSlice> Slices(ClassicDimension dimension)
    {
        var sorted = groups[dimension].OrderByDescending(p => p.Value.TotalTokens).ToArray();
        var slices = sorted.Take(6).Select(p => new ClassicSlice(p.Key, p.Value)).ToList();
        var other = sorted.Skip(6).Aggregate(default(UsageAmount), (sum, p) => sum + p.Value);
        if (other.TotalTokens > 0) slices.Add(new("其他", other));
        return slices;
    }

    public static string Tokens(long count, bool chinese = false, bool center = false)
    {
        if (chinese && count >= 1000)
        {
            decimal scale = (decimal)Math.Pow(10, Math.Floor(Math.Log10(count)) - 2);
            decimal rounded = Math.Round(count / scale, MidpointRounding.AwayFromZero) * scale;
            var (unit, suffix) = rounded switch {
                >= 1e12m => (1e12m, "万亿"), >= 1e11m => (1e11m, "千亿"), >= 1e8m => (1e8m, "亿"),
                >= 1e7m => (1e7m, "千万"), >= 1e4m => (1e4m, "万"), _ => (1000m, "千") };
            return (rounded / unit).ToString("0.###", CultureInfo.InvariantCulture) + suffix;
        }
        if (center && count >= 1_000_000_000) return FormattableString.Invariant($"{count / 1e9:F1}B");
        if (count >= 1_000_000) return FormattableString.Invariant($"{count / 1e6:F1}M");
        if (count >= (center ? 1000 : 10000)) return FormattableString.Invariant($"{count / 1e3:F1}K");
        return count.ToString(chinese ? "0" : "N0", CultureInfo.InvariantCulture);
    }

    public static string Duration(double seconds)
    {
        if (seconds <= 0) return "0m";
        var t = TimeSpan.FromSeconds(seconds);
        if (t.Days > 0) return t.Hours == 0 ? $"{t.Days}d" : $"{t.Days}d {t.Hours}h";
        if (t.Hours > 0) return t.Minutes == 0 ? $"{t.Hours}h" : $"{t.Hours}h {t.Minutes}m";
        return $"{Math.Max(1, t.Minutes)}m";
    }
}
