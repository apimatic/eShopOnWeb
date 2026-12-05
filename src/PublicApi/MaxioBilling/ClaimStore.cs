using System;
using System.Collections.Concurrent;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Claims a write before the Maxio call is made, so a second concurrent caller is refused
/// (key already present) before it reaches Maxio. Released when the call finishes.
/// </summary>
public class ClaimStore
{
    private readonly ConcurrentDictionary<string, DateTime> _claims = new(StringComparer.OrdinalIgnoreCase);

    public IDisposable Claim(string key)
    {
        if (!_claims.TryAdd(key, DateTime.UtcNow))
        {
            throw new MaxioException(409, "The same request is already in progress.");
        }
        return new Releaser(this, key);
    }

    private sealed class Releaser(ClaimStore store, string key) : IDisposable
    {
        public void Dispose() => store._claims.TryRemove(key, out _);
    }
}
