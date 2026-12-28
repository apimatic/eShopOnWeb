using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Settles repeats, races and dropped calls against what the provider holds now: callers of one key take
/// turns inside this process (fixed set of locks, nothing kept per key), find -> write -> re-find on failure.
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
            try
            {
                return await write(ct);
            }
            // a refusal, an unreadable answer, a dropped connection or a timeout: the write may have landed
            catch (Exception ex) when (ex is SdkConnectionException or ApiException)
            {
                T? landed = null;
                try { landed = await find(ct); }
                catch (Exception findEx) when (findEx is SdkException) { /* keep the original failure */ }
                if (landed is not null) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}
