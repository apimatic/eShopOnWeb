using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Serializes subscribe operations per user within this process. This is the primary defense
/// against the classic double-click race (check-then-act): two simultaneous requests from the
/// same shopper cannot both observe "no subscription" and both create one.
///
/// For multi-instance deployments this in-process gate is complemented by Maxio's
/// uniqueness_token duplicate prevention (see SubscriptionService); together they cover
/// single-instance races deterministically and cross-instance races best-effort.
/// </summary>
public interface ISubscribeGate
{
    /// <summary>
    /// Waits until no other subscribe operation for this user is in progress, then returns a
    /// handle whose disposal releases the gate.
    /// </summary>
    Task<IDisposable> AcquireAsync(string userId, CancellationToken cancellationToken);
}

public class SubscribeGate : ISubscribeGate
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(string userId, CancellationToken cancellationToken)
    {
        var gate = _gates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Handle(gate);
    }

    private sealed class Handle : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private int _released;

        internal Handle(SemaphoreSlim gate) => _gate = gate;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _gate.Release();
            }
        }
    }
}