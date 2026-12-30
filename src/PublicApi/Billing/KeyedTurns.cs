using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Makes concurrent requests for the same key (e.g. a double-clicked subscribe) take turns, so the second one
/// sees what the first one did. A fixed set of locks picked by the key's hash: memory does not grow with the
/// number of users or keys. Process-local — a multi-instance deployment needs a distributed lock instead.
/// Never nest two <see cref="RunAsync{T}"/> calls: two keys can share a lock.
/// </summary>
public sealed class KeyedTurns
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> work, CancellationToken cancellationToken)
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
