using System;
using System.Linq;
using System.Threading;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Shared across all typed clients for this site, including during handler rotation.
public sealed class MaxioLimits
{
    private long _pausedUntil;
    internal bool IsThrottled => Environment.TickCount64 < Interlocked.Read(ref _pausedUntil);
    internal void Pause() => Interlocked.Exchange(ref _pausedUntil, Environment.TickCount64 + 120_000);
    internal SemaphoreSlim Requests { get; } = new(4, 4);

    // Bounded stripes serialize local double clicks without retaining user identifiers.
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    internal SemaphoreSlim ForUser(string userId) => _locks[(uint)userId.GetHashCode() % _locks.Length];
}
