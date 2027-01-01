using System;
using System.Linq;
using System.Threading;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Shared across HttpClient lifetimes. Fixed stripes keep the lock count bounded.
public sealed class MaxioConcurrency
{
    private readonly SemaphoreSlim[] _enrollments = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal SemaphoreSlim Requests { get; } = new(4, 4);

    internal SemaphoreSlim ForShopper(string userId) =>
        _enrollments[(uint)userId.GetHashCode() % _enrollments.Length];

    private long _resumeAt;
    internal bool IsThrottled => DateTime.UtcNow.Ticks < Interlocked.Read(ref _resumeAt);

    internal void BackOff() => Interlocked.Exchange(ref _resumeAt, DateTime.UtcNow.AddMinutes(2).Ticks);
}
