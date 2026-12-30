using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles a repeated, raced or dropped write against Maxio's own record: callers of one key take turns inside
/// the process, find first, write, and after a refusal or a transport failure find again.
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
            if (await find(ct) is { } done)
            {
                return done;
            }
            try
            {
                return await write(ct);
            }
            catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
            {
                if (await find(ct) is { } landed)
                {
                    return landed;
                }
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}
