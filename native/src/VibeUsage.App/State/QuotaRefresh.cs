using System.Collections.Generic;
using System.Linq;
using VibeUsage.Backend;

namespace VibeUsage.App.State;

/// <summary>
/// The backend admits one quota read at a time. The card shows progress for the products being read.
/// </summary>
public static class QuotaRefresh
{
    /// <summary>A read is running somewhere, including the start-up wait for the proxy.</summary>
    public static bool Busy(QuotaCache? cache) => cache?.Refreshing == true;

    /// <summary>
    /// The subscriptions being read. The backend names them, except while it
    /// waits for the proxy at start-up (<c>refreshing</c> with no providers):
    /// then every enabled subscription is about to be read.
    /// </summary>
    public static IReadOnlySet<Provider>? Reading(QuotaCache? cache, IReadOnlyList<Provider> enabled)
    {
        if (cache is not { Refreshing: true }) return null;
        if (cache.Scope is { } provider) return new HashSet<Provider> { provider };
        return (cache.Providers.Length > 0 ? cache.Providers : enabled).ToHashSet();
    }
}
