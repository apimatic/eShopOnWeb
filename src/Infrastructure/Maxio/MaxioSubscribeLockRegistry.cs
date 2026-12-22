using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Serialises subscription operations per customer reference within this process, so that
/// near-simultaneous double-clicks cannot slip past the "already subscribed" check and
/// create two subscriptions.
/// </summary>
/// <remarks>
/// This is a single-instance guard. Across instances (or across processes), idempotency is
/// guaranteed by the reference-based customer lookup plus Maxio's uniqueness-token duplicate
/// prevention — see <see cref="MaxioSubscriptionService"/>. Keys are customer references
/// (eShopOnWeb usernames), which are naturally bounded; entries are intentionally never
/// removed.
/// </remarks>
public sealed class MaxioSubscribeLockRegistry
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Lease(gate);
    }

    private sealed class Lease : IAsyncDisposable
    {
        private readonly SemaphoreSlim _gate;
        private int _released;

        public Lease(SemaphoreSlim gate) => _gate = gate;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _gate.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}