using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settles a write against what the user holds at Maxio: callers of one key take turns in this process,
/// find -> else write (sent once) -> on a refusal or unknown outcome find again. Keeps a fixed set of locks only.
/// </summary>
public sealed class Settle
{
    /// <summary>Every write is sent once: no SDK retries.</summary>
    public static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private readonly SemaphoreSlim[] _turns =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<RequestOptions, CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns[(int)((uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_turns.Length)];
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } held) return held;
            try { return await write(SendOnce, ct); }
            catch (Exception ex) when (ex is SdkConnectionException
                                       || ex is ResponseDeserializationException
                                       || ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }
}
