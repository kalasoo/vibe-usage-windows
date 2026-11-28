using System;
using System.Globalization;
using VibeUsage.Backend;
using VibeUsage.Display;

namespace VibeUsage.App.State;

/// <summary>
/// The backend's usage query for a period of 近期消耗, the same three shapes
/// the Tauri panel sends (<c>src/lib/formatters.ts</c>): 今天 from local
/// midnight; 24H, 7D, 30D, 90D as a day count; a custom range from its first
/// local midnight to the last millisecond of its last day, with the IANA zone
/// the dates were picked in.
/// </summary>
public static class UsageQueries
{
    public static UsageQuery For(UsageRange range, DateTimeOffset now, TimeZoneInfo zone) => range.Period switch
    {
        Period.Today => new UsageQuery.From(Iso(range.Bounds(now, zone).Start)),
        Period.RollingDay => new UsageQuery.Days(1),
        Period.SevenDays => new UsageQuery.Days(7),
        Period.ThirtyDays => new UsageQuery.Days(30),
        Period.NinetyDays => new UsageQuery.Days(90),
        _ => new UsageQuery.Custom(Iso(range.Bounds(now, zone).Start), Iso(range.InclusiveCustomEnd(zone)!.Value), Iana(zone)),
    };

    private static string Iso(DateTimeOffset instant) =>
        instant.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>The zone's IANA name (Windows ids are converted); UTC when there is none.</summary>
    public static string Iana(TimeZoneInfo zone)
    {
        if (zone.HasIanaId) return zone.Id;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : "UTC";
    }
}

/// <summary>Active time for the selected period: the report, or that it is still on its way.</summary>
public sealed record ActivityState(ActivityReport? Report, bool Loading);
