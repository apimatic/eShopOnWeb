using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settles repeats, races and dropped calls against the provider's own record: callers of one key take turns
/// in this process; find -> else write -> on any failure find again. Nothing is stored that could go stale.
/// </summary>
public sealed class Converge
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private readonly ConcurrentDictionary<string, Turn> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        Turn turn;
        lock (_turns)
        {
            turn = _turns.GetOrAdd(key, _ => new Turn());
            turn.Users++;
        }
        try
        {
            await turn.Gate.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } done) return done;
                try
                {
                    return await write(ct);
                }
                catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
                {
                    // refused (exists / taken / invalid), unreadable reply, dropped or timed out: the provider's record decides
                    if (await find(ct) is { } landed) return landed;
                    throw;
                }
            }
            finally
            {
                turn.Gate.Release();
            }
        }
        finally
        {
            lock (_turns)
            {
                if (--turn.Users == 0) _turns.TryRemove(key, out _);
            }
        }
    }
}
