using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settles repeated and ambiguous writes against the provider's own record.
/// Callers of one key take turns inside this process; the provider's record settles
/// everything else (another instance, a restart, a dropped connection).
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken cancellationToken) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(cancellationToken);
        try
        {
            if (await find(cancellationToken) is { } alreadyDone)
            {
                return alreadyDone;
            }

            try
            {
                return await write(cancellationToken);
            }
            catch (Exception ex) when (ex is SdkConnectionException
                                       || (ex is ApiException api && (int)api.StatusCode is >= 400 and < 500))
            {
                if (await find(cancellationToken) is { } landed)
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
