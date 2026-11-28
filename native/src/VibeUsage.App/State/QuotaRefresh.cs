using System.Collections.Generic;
using System.Linq;
using VibeUsage.Backend;

namespace VibeUsage.App.State;

/// <summary>
/// What the backend's quota cache says about reads in flight, for the
/// 订阅配额 card. The backend has one refresh command, which reads every
/// enabled subscription; until it can read just one (「只刷一家」, #95,
/// awaiting the maintainer's approval) 「刷新额度」 and 「重试」 are a read
/// of everything, so they wait for any read in flight, not only the one on
/// screen (a click would queue a second full read: requests the user did
/// not need, rule 5 of the network-privacy principle).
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
    public static IReadOnlySet<Provider>? Reading(QuotaCache? cache, IReadOnlyList<Provider> enabled) =>
        cache is { Refreshing: true } c ? (c.Providers.Length > 0 ? c.Providers : enabled).ToHashSet() : null;
}
