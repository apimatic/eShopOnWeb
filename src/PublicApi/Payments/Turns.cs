using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Serialises work per key on a fixed set of locks picked by the key's hash: two copies of the same repeat
/// request take turns, and nothing is retained per key or per user.
/// </summary>
public sealed class Turns
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> TakeAsync<T>(string key, Func<Task<T>> work, CancellationToken ct = default)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }
}
