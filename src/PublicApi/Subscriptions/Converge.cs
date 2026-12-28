using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settles a repeat, a race or a dropped call against the provider's own record.
/// Callers of one key take turns inside this process (striped locks, nothing stored per key);
/// find -> write -> on failure find again. Maxio's record is the only state.
/// </summary>
public sealed class Converge
{
    private const int Stripes = 64;
    private readonly SemaphoreSlim[] _turns = CreateTurns();

    private static SemaphoreSlim[] CreateTurns()
    {
        var turns = new SemaphoreSlim[Stripes];
        for (var i = 0; i < turns.Length; i++) turns[i] = new SemaphoreSlim(1, 1);
        return turns;
    }

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns[(uint)StringComparer.Ordinal.GetHashCode(key) % Stripes];
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done) return done;
            try
            {
                return await write(ct);
            }
            catch (Exception ex) when (IsSettleable(ex))
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }

    // Refusal, unreadable answer, transport failure or timeout: the write may have landed.
    private static bool IsSettleable(Exception ex) =>
        ex is SdkConnectionException
        || ex is ResponseDeserializationException
        || ex is ApiException { StatusCode: >= HttpStatusCode.BadRequest };
}
