using System;
using System.Linq;
using System.Threading;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioRequestLimits
{
    // Bound memory independently of the number of shoppers. Different plans for the
    // same shopper also share a lock, since they can race to create the customer.
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private long _resumeAt;

    internal SemaphoreSlim ForCustomer(string userId) => _locks[(uint)userId.GetHashCode() % _locks.Length];
    internal bool IsPaused => Environment.TickCount64 < Interlocked.Read(ref _resumeAt);
    internal void Pause() => Interlocked.Exchange(ref _resumeAt, Environment.TickCount64 + 120_000);
}
