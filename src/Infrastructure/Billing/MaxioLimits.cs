using System;
using System.Linq;
using System.Threading;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Shared by all typed clients for this site. Stripes bound memory independently of user count.
public sealed class MaxioLimits
{
    private readonly SemaphoreSlim[] _signups = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private long _resumeAt;

    internal SemaphoreSlim Requests { get; } = new(4, 4);
    internal SemaphoreSlim SignupFor(string userId) => _signups[(uint)userId.GetHashCode() % _signups.Length];
    internal bool IsPaused => Environment.TickCount64 < Interlocked.Read(ref _resumeAt);
    internal void Pause() => Interlocked.Exchange(ref _resumeAt, Environment.TickCount64 + 120_000);
}
