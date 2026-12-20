using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Serializes the ensure-customer / subscribe critical section per shopper. Maxio is the system
/// of record: the in-process lock closes the double-click race within an API instance, while
/// deterministic references and lookup-before-create keep repeat requests idempotent across
/// restarts. The spec does not document subscription.reference uniqueness, so multi-instance
/// concurrency still depends on the provider rejecting a duplicate reference; see the
/// duplicate-reference handling in SubscriptionService.
/// </summary>
internal interface ISubscriptionLock
{
    Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken cancellationToken);
}

internal sealed class SubscriptionLock : ISubscriptionLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var semaphore = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new Lease(semaphore);
    }

    private sealed class Lease : IAsyncDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private int _released;

        public Lease(SemaphoreSlim semaphore) => _semaphore = semaphore;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _semaphore.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}
