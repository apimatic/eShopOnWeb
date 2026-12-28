using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// find -> write -> (on a refusal / dropped call) find again. Callers of one key take turns inside this process;
/// Maxio's own record is the only state a repeat is settled against, so nothing stale can outlive a request.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken readToken, CancellationToken writeToken) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(readToken);
        try
        {
            if (await find(readToken) is { } done) return done;
            try
            {
                return await write(writeToken);
            }
            catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
            {
                // Exists / taken / in progress, or the write landed although the call failed.
                if (await find(writeToken) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}
