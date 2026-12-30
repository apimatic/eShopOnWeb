using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Serializes concurrent copies of the same request (a double-click, a client retry) on a fixed set of locks
/// picked by the key's hash. Memory is constant: nothing is allocated per user or per key, so nothing is left
/// behind. In-process only; a multi-instance deployment needs a distributed lock in front of the same flow.
/// </summary>
public sealed class KeyedTurns
{
    private readonly SemaphoreSlim[] _locks;

    public KeyedTurns(int stripes = 64)
    {
        _locks = Enumerable.Range(0, stripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    }

    public async Task<T> TakeAsync<T>(string key, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await work();
        }
        finally
        {
            gate.Release();
        }
    }
}
