using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Process-wide cache of the plan catalog. Plans change rarely and are read on every "browse" and
/// "subscribe" request, so a short-lived snapshot keeps us well inside Maxio's rate limits.
/// Refreshes are single-flight: concurrent callers wait for one load instead of stampeding.
/// </summary>
public sealed class MaxioPlanCatalogCache
{
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly TimeProvider _timeProvider;
    private volatile Snapshot? _snapshot;

    public MaxioPlanCatalogCache(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Returns the cached plans for <paramref name="key"/> when they are younger than
    /// <paramref name="maxAge"/>; otherwise loads, stores and returns a fresh list.
    /// </summary>
    public async Task<IReadOnlyList<SubscriptionPlan>> GetAsync(string key,
        TimeSpan maxAge,
        Func<CancellationToken, Task<IReadOnlyList<SubscriptionPlan>>> load,
        CancellationToken cancellationToken)
    {
        if (TryGetFresh(key, maxAge, out var plans))
        {
            return plans;
        }

        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            if (TryGetFresh(key, maxAge, out plans))
            {
                return plans;
            }

            plans = await load(cancellationToken);
            _snapshot = new Snapshot(key, plans, _timeProvider.GetUtcNow());
            return plans;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private bool TryGetFresh(string key, TimeSpan maxAge, out IReadOnlyList<SubscriptionPlan> plans)
    {
        var snapshot = _snapshot;
        if (snapshot is not null
            && string.Equals(snapshot.Key, key, StringComparison.Ordinal)
            && _timeProvider.GetUtcNow() - snapshot.FetchedAt < maxAge)
        {
            plans = snapshot.Plans;
            return true;
        }

        plans = Array.Empty<SubscriptionPlan>();
        return false;
    }

    private sealed record Snapshot(string Key, IReadOnlyList<SubscriptionPlan> Plans, DateTimeOffset FetchedAt);
}
