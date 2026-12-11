using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Callers of one key take turns inside this process; Maxio's own record settles the rest
/// (other instances, restarts, dropped calls). Nothing is stored that could go stale.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<(T Value, bool Created)> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done) return (done, false);
            try { return (await write(ct), true); }
            catch (Exception ex) when (ex is SdkConnectionException
                                       || ex is ApiException { StatusCode: >= (System.Net.HttpStatusCode)400 and < (System.Net.HttpStatusCode)500 }
                                       || ex is ResponseDeserializationException)
            {
                if (await find(ct) is { } landed) return (landed, false);
                throw;
            }
        }
        finally { turn.Release(); }
    }
}
