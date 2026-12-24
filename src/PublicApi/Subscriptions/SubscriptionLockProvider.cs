using System.Collections.Concurrent;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// In-process serialization for enrollment attempts. Cross-process safety is
/// provided by Maxio's unique customer/subscription reference constraints.
/// </summary>
public interface ISubscriptionLockProvider
{
    SemaphoreSlim GetLock(string key);
}

public sealed class SubscriptionLockProvider : ISubscriptionLockProvider
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public SemaphoreSlim GetLock(string key) =>
        _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
}