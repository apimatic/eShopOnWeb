using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Callers of one key take turns inside this process; the provider's record settles the rest
/// (other instances, restarts, dropped calls). Fixed set of locks shared by hash: nothing is kept per key.
/// </summary>
public sealed class Converge
{
    private readonly SemaphoreSlim[] _turns =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns[(int)((uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_turns.Length)];
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } held) return held;
            try { return await write(ct); }
            catch (Exception ex) when (ex is SdkConnectionException
                                       || ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }
}
