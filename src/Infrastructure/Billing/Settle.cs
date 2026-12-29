using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Settles a write against what the user holds at the provider: callers of one key take turns in this process,
/// find first, else write exactly once, and re-find after a 4xx or a dropped call. Keeps a fixed set of locks and nothing per key.
/// </summary>
public sealed class Settle
{
    /// <summary>Every write is sent once; the SDK would otherwise resend on 503/408/425/429 (any verb) and DELETE/PUT on 5xx.</summary>
    public static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly SemaphoreSlim[] _turns =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<RequestOptions, CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns[(int)((uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_turns.Length)];
        await turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await find(ct).ConfigureAwait(false) is { } held) return held;
            try
            {
                return await write(SendOnce, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SdkConnectionException
                                       || ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
            {
                if (await find(ct).ConfigureAwait(false) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}
