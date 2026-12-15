using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Settles repeated and ambiguous writes against the provider's own record.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken cancellationToken) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(cancellationToken);
        try
        {
            if (await find(cancellationToken) is { } done)
            {
                return done;
            }

            try
            {
                return await write(cancellationToken);
            }
            catch (Exception ex) when (ex is SdkConnectionException
                                       || (ex is ApiException api
                                           && (int)api.StatusCode is >= 400 and < 500))
            {
                if (await FindAfterFailureAsync(find, cancellationToken) is { } landed)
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

    private static async Task<T?> FindAfterFailureAsync<T>(
        Func<CancellationToken, Task<T?>> find, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (await find(cancellationToken) is { } found)
            {
                return found;
            }

            if (attempt < 4)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
            }
        }

        return null;
    }
}
