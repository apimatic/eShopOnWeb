using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Settles a write against the provider's own record. Callers of one key take turns in this process;
/// find -> else write -> on a refusal / transport failure / timeout, find again. Nothing is stored that
/// could outlive a request: the provider's record is the only state a repeat is settled against.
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
            catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
            {
                // refused, exists, in progress, dropped, timed out or unreadable: ask the provider what it holds
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}
