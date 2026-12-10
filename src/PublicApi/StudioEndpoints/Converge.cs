using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Settles a write against the provider's own record: callers of one key take turns inside the process,
/// find by the key first, write, and on any failure find again. Nothing is stored that can go stale.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done) return done;
            try
            {
                return await write(ct);
            }
            catch (Exception ex) when (ex is SdkException)
            {
                // refused, in progress, timed out or dropped: the record decides
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
            if (turn.CurrentCount == 1) _turns.TryRemove(new System.Collections.Generic.KeyValuePair<string, SemaphoreSlim>(key, turn));
        }
    }
}
