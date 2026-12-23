using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Process-wide state shared by all subscribe requests (register as a singleton):
/// <list type="bullet">
/// <item>a keyed lock, so two requests for the same shopper (a double-click) never run their
/// check-then-create sequence concurrently in this process;</item>
/// <item>a record of uniqueness tokens the billing system has already consumed without producing a
/// subscription, so the next attempt is not refused as a duplicate for the rest of the provider's
/// duplicate-prevention window.</item>
/// </list>
/// Requests racing across processes are caught by the billing system's own duplicate prevention.
/// </summary>
public sealed class SubscriptionRequestCoordinator
{
    private const int StripeCount = 64;
    private const int MaxTrackedTokens = 2048;

    // The billing system refuses a repeated uniqueness token for 60 minutes.
    private static readonly TimeSpan _tokenLifetime = TimeSpan.FromMinutes(60);

    private readonly SemaphoreSlim[] _stripes =
        Enumerable.Range(0, StripeCount).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly ConcurrentDictionary<string, SpentToken> _spentTokens = new(StringComparer.Ordinal);

    /// <summary>Waits for exclusive access to <paramref name="key"/>; dispose the result to release it.</summary>
    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        var stripe = _stripes[(uint)StringComparer.Ordinal.GetHashCode(key) % StripeCount];
        await stripe.WaitAsync(cancellationToken);
        return new Releaser(stripe);
    }

    /// <summary>How many tokens for <paramref name="intentKey"/> are known to be spent; feeds the next token.</summary>
    public int GetAttempt(string intentKey) =>
        _spentTokens.TryGetValue(intentKey, out var spent) && spent.ExpiresAt > DateTimeOffset.UtcNow
            ? spent.Count
            : 0;

    /// <summary>Records that the current token for <paramref name="intentKey"/> was consumed by the billing system.</summary>
    public void MarkTokenSpent(string intentKey)
    {
        var now = DateTimeOffset.UtcNow;
        if (_spentTokens.Count >= MaxTrackedTokens)
        {
            foreach (var entry in _spentTokens.Where(e => e.Value.ExpiresAt <= now).ToList())
            {
                _spentTokens.TryRemove(entry.Key, out _);
            }
            if (_spentTokens.Count >= MaxTrackedTokens)
            {
                _spentTokens.Clear();
            }
        }

        _spentTokens.AddOrUpdate(intentKey,
            _ => new SpentToken(1, now + _tokenLifetime),
            (_, spent) => new SpentToken(spent.ExpiresAt > now ? spent.Count + 1 : 1, now + _tokenLifetime));
    }

    private readonly record struct SpentToken(int Count, DateTimeOffset ExpiresAt);

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _semaphore;

        public Releaser(SemaphoreSlim semaphore) => _semaphore = semaphore;

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }
}
