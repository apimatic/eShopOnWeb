using System.Collections.Concurrent;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims taken before a Maxio write so that a second concurrent caller is stopped before it reaches the provider.
/// </summary>
public class ClaimStore
{
    private readonly ConcurrentDictionary<string, byte> _claims = new();
    public bool TryClaim(string key) => _claims.TryAdd(key, 0);
    public void Release(string key) => _claims.TryRemove(key, out _);
}
