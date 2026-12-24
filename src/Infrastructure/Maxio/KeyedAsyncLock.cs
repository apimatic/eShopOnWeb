using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Process-local keyed async lock. Serialises subscribe attempts for the same
/// customer so a double-click cannot create duplicate subscriptions within
/// this application instance. Cross-instance idempotency is still enforced by
/// the Maxio customer reference and the existing-subscription check.
/// </summary>
internal interface IKeyedAsyncLock
{
    Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default);
}

internal sealed class KeyedAsyncLock : IKeyedAsyncLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        var semaphore = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new Releaser(semaphore);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;

        public Releaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose() => _semaphore.Release();
    }
}