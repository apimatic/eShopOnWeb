using System;
using System.Collections.Concurrent;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Claim taken before each Maxio write so a concurrent duplicate request is refused before it reaches Maxio.
/// Held in process memory (see maxio-advanced-billing-plan.md, assumptions).
/// </summary>
public sealed class BillingClaims
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, DateTime> _claims = new();

    public bool TryClaim(string key)
    {
        var now = DateTime.UtcNow;
        if (_claims.TryAdd(key, now)) return true;
        // expire a stale claim (a request that never settled)
        if (_claims.TryGetValue(key, out var at) && now - at > Ttl && _claims.TryUpdate(key, now, at)) return true;
        return false;
    }

    public void Release(string key) => _claims.TryRemove(key, out _);
}
