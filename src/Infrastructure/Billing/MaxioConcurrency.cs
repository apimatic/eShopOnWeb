using System;
using System.Linq;
using System.Threading;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Shared by all clients for this site. Stripes bound memory without keeping user IDs alive.
public sealed class MaxioConcurrency
{
    private readonly SemaphoreSlim[] _enrollments = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private long _resumeAt;

    internal SemaphoreSlim Requests { get; } = new(4, 4);
    internal SemaphoreSlim EnrollmentFor(string userId) => _enrollments[(uint)userId.GetHashCode() % _enrollments.Length];
    internal bool IsPaused => DateTime.UtcNow.Ticks < Interlocked.Read(ref _resumeAt);
    internal void Pause() => Interlocked.Exchange(ref _resumeAt, DateTime.UtcNow.AddMinutes(2).Ticks);
}
