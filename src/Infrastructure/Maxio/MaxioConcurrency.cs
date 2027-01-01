using System;
using System.Linq;
using System.Threading;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Shared by all clients for the configured site. Bounded stripes avoid retaining user IDs.
public sealed class MaxioConcurrency
{
    private readonly SemaphoreSlim[] _enrollments = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private long _resumeAt;

    internal SemaphoreSlim Requests { get; } = new(4, 4);

    internal SemaphoreSlim EnrollmentFor(string userId) =>
        _enrollments[(uint)StringComparer.Ordinal.GetHashCode(userId) % _enrollments.Length];

    internal bool IsThrottled => Environment.TickCount64 < Interlocked.Read(ref _resumeAt);

    internal void Pause() => Interlocked.Exchange(ref _resumeAt, Environment.TickCount64 + 120_000);
}
