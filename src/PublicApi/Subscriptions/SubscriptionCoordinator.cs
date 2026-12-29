using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Singleton. A fixed set of striped locks (nothing is kept per user or key) serialises
/// concurrent copies of the same write inside this process, and a semaphore keeps the
/// number of concurrent Maxio calls within the site limit.
/// </summary>
public sealed class SubscriptionCoordinator
{
    private const int MaxConcurrentMaxioCalls = 4;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SemaphoreSlim _gate = new(MaxConcurrentMaxioCalls, MaxConcurrentMaxioCalls);

    public async Task<T> TakeTurnAsync<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var turn = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await turn.WaitAsync(ct);
        try { return await work(); }
        finally { turn.Release(); }
    }

    public async Task<T> ThrottledAsync<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await call(); }
        finally { _gate.Release(); }
    }
}
