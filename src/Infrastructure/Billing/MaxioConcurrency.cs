using System;
using System.Linq;
using System.Threading;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Shared by all clients for the configured site. Fixed stripes avoid retaining one lock per shopper.
public sealed class MaxioConcurrency
{
    private readonly SemaphoreSlim[] _shoppers = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private long _resumeAt;

    internal SemaphoreSlim Requests { get; } = new(4, 4);
    internal SemaphoreSlim ForShopper(string id) => _shoppers[(uint)id.GetHashCode() % _shoppers.Length];
    internal bool Paused => DateTime.UtcNow.Ticks < Interlocked.Read(ref _resumeAt);
    internal void BackOff() => Interlocked.Exchange(ref _resumeAt, DateTime.UtcNow.AddMinutes(2).Ticks);
}
