using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Callers of one key take turns inside this process (striped, so memory is bounded and nothing outlives a request).
/// Maxio's own record settles everything beyond one process.
/// </summary>
public sealed class KeyedGate
{
    private readonly SemaphoreSlim[] _stripes;

    public KeyedGate(int stripes = 64)
    {
        _stripes = new SemaphoreSlim[stripes];
        for (var i = 0; i < stripes; i++) _stripes[i] = new SemaphoreSlim(1, 1);
    }

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> action, CancellationToken ct)
    {
        var stripe = _stripes[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_stripes.Length];
        await stripe.WaitAsync(ct);
        try { return await action(); }
        finally { stripe.Release(); }
    }
}
