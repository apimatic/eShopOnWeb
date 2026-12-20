using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Serializes subscribe attempts for the same shopper inside this process so a
/// double-click cannot create two Maxio customers or subscriptions. Maxio's
/// customer reference lookup is the cross-process guard; this lock closes the
/// read-then-write race within an instance.
/// </summary>
public sealed class SubscriptionIdempotencyLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks =
        new(StringComparer.OrdinalIgnoreCase);

    public SemaphoreSlim For(string customerReference) =>
        _locks.GetOrAdd(customerReference, _ => new SemaphoreSlim(1, 1));
}
