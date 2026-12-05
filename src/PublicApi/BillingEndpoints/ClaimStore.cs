using System;
using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// In-flight claims taken before a Maxio create call, so a second identical request is refused (409)
/// before it reaches Maxio. The key is the dictionary key; TryAdd refuses the second claimant.
/// </summary>
public class ClaimStore
{
    private readonly ConcurrentDictionary<string, byte> _claims = new();

    public IDisposable Claim(string key)
    {
        if (!_claims.TryAdd(key, 0))
        {
            throw new DuplicateException("An identical request is already being processed.");
        }
        return new Release(_claims, key);
    }

    private sealed class Release(ConcurrentDictionary<string, byte> claims, string key) : IDisposable
    {
        public void Dispose() => claims.TryRemove(key, out _);
    }
}
