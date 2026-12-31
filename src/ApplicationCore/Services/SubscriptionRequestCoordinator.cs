using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Process-wide state for signups. Register as a singleton.
/// </summary>
public class SubscriptionRequestCoordinator
{
    // A fixed set of stripes keeps memory bounded however many shoppers there are.
    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ConcurrentDictionary<string, int> _rejections = new();

    /// <summary>Serializes signups for one customer so that concurrent requests see each other's result.</summary>
    public async Task<IDisposable> LockAsync(string customerReference, CancellationToken cancellationToken)
    {
        var stripe = _stripes[(uint)customerReference.GetHashCode() % _stripes.Length];
        await stripe.WaitAsync(cancellationToken);
        return new Releaser(stripe);
    }

    public int RejectionCount(long customerId, string planHandle) =>
        _rejections.GetValueOrDefault(Key(customerId, planHandle));

    /// <summary>
    /// The billing system burns an idempotency key even when it rejects the request,
    /// so the next attempt needs a different one.
    /// </summary>
    public void RecordRejection(long customerId, string planHandle) =>
        _rejections.AddOrUpdate(Key(customerId, planHandle), 1, (_, count) => count + 1);

    private static string Key(long customerId, string planHandle) => $"{customerId}|{planHandle}";

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _semaphore;

        public Releaser(SemaphoreSlim semaphore) => _semaphore = semaphore;

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }
}
