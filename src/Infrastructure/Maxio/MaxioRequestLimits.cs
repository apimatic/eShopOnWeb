using System;
using System.Linq;
using System.Threading;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Shared across all typed clients for the configured site.
public sealed class MaxioRequestLimits
{
    private long _resumeAt;
    internal SemaphoreSlim Requests { get; } = new(4, 4);
    internal bool IsThrottled => Environment.TickCount64 < Interlocked.Read(ref _resumeAt);
    internal void Pause() => Interlocked.Exchange(ref _resumeAt, Environment.TickCount64 + 120_000);

    // A bounded set of locks avoids retaining an entry for every shopper ever seen.
    private readonly SemaphoreSlim[] _signups = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    internal SemaphoreSlim SignupFor(string userId) => _signups[(uint)userId.GetHashCode() % _signups.Length];
}
