using System;
using System.Linq;
using System.Threading;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// One instance per host. Remote references and uniqueness tokens also protect across hosts.
public sealed class MaxioConcurrency
{
    internal SemaphoreSlim Requests { get; } = new(4, 4);
    private long _resumeAt;
    internal bool IsThrottled => Environment.TickCount64 < Interlocked.Read(ref _resumeAt);
    internal void BackOff() => Interlocked.Exchange(ref _resumeAt, Environment.TickCount64 + 120_000);

    // Serialize enrollment for one account without retaining a lock for every shopper forever.
    private readonly SemaphoreSlim[] _enrollments = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal SemaphoreSlim ForUser(string userId) => _enrollments[(uint)userId.GetHashCode() % _enrollments.Length];
}
