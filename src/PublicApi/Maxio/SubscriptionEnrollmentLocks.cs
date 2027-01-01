using System.Collections.Concurrent;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class SubscriptionEnrollmentLocks
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public SemaphoreSlim For(string userId, string planHandle)
    {
        var key = $"{userId.Length}:{userId}{planHandle}";
        return _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
    }
}
