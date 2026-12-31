using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// State shared between requests to keep subscribing idempotent. Register as a singleton.
/// </summary>
public class SubscriptionRequestCoordinator
{
    /// <summary>Matches the billing system's request cut-off, so an in-flight request is covered.</summary>
    private static readonly TimeSpan _tokenWindow = TimeSpan.FromSeconds(120);

    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ConcurrentDictionary<string, int> _generations = new();
    private readonly TimeProvider _timeProvider;

    public SubscriptionRequestCoordinator(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    /// <summary>Serializes work for one shopper within this process (double-clicks).</summary>
    public async Task<IDisposable> LockAsync(string customerReference, CancellationToken cancellationToken)
    {
        var stripe = _locks[(uint)StringComparer.Ordinal.GetHashCode(customerReference) % (uint)_locks.Length];
        await stripe.WaitAsync(cancellationToken);
        return new Releaser(stripe);
    }

    /// <summary>
    /// A token that is identical for identical requests made close together, even from different
    /// instances of the application.
    /// </summary>
    /// <remarks>
    /// The billing system also remembers the tokens of requests it rejected, so the token must change
    /// after a rejection (<see cref="Renew"/>) and, to recover after a restart, over time.
    /// </remarks>
    public string CreateToken(string operationKey)
    {
        var window = _timeProvider.GetUtcNow().ToUnixTimeSeconds() / (long)_tokenWindow.TotalSeconds;
        var generation = _generations.GetValueOrDefault(operationKey);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{operationKey}|{window}|{generation}"));
        return Convert.ToHexString(hash);
    }

    /// <summary>Call when a request is known to have had no effect and may be sent again.</summary>
    public void Renew(string operationKey) => _generations.AddOrUpdate(operationKey, 1, (_, generation) => generation + 1);

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;

        public Releaser(SemaphoreSlim semaphore) => _semaphore = semaphore;

        public void Dispose() => _semaphore.Release();
    }
}
