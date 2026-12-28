using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settles a write against the provider's own record: take a turn for the key, find, else write, and on a
/// refusal / transport failure / timeout find again and answer with what the provider holds.
/// Nothing is stored that could outlive the request.
/// </summary>
public sealed class Converge
{
    private readonly KeyedTurns _turns = new();

    public int ActiveKeys => _turns.Count;

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        using var _ = await _turns.WaitAsync(key, ct).ConfigureAwait(false);
        if (await find(ct).ConfigureAwait(false) is { } done) return done;
        try
        {
            return await write(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SdkConnectionException
                                   || ex is ApiException { StatusCode: >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError })
        {
            if (await find(ct).ConfigureAwait(false) is { } landed) return landed;
            throw;
        }
    }
}
