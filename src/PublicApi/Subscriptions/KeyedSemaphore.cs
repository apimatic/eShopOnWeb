using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Serializes operations that must not race for the same logical key (for example a double-click
/// on Subscribe). Process-local by design; the deterministic Maxio references are the durable guard.
/// </summary>
public interface IKeyedSemaphore
{
    Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken);
}

internal sealed class KeyedSemaphore : IKeyedSemaphore
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _semaphores = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var semaphore = _semaphores.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        return new Releaser(semaphore);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private bool _released;

        public Releaser(SemaphoreSlim semaphore) => _semaphore = semaphore;

        public void Dispose()
        {
            if (_released)
            {
                return;
            }

            _semaphore.Release();
            _released = true;
        }
    }
}
