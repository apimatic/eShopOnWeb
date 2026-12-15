using System;
using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Serializes callers that ask for the same thing inside this process and settles every
/// ambiguous write against the record Maxio actually holds.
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
            if (await find(cancellationToken) is { } done)
            {
                return done;
            }

            try
            {
                return await write(cancellationToken);
            }
            catch (Exception ex) when (ex is SdkConnectionException ||
                (ex is ApiException api && (int)api.StatusCode is >= (int)HttpStatusCode.BadRequest and < (int)HttpStatusCode.InternalServerError))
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
