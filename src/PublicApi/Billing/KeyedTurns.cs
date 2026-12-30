using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Serializes concurrent copies of the same repeatable write (a double-click) on a fixed set of locks picked by
/// the key's hash. Nothing is allocated per user or per key, so nothing is left behind. Process-local only.
/// </summary>
public sealed class KeyedTurns
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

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
