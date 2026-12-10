using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Settles a repeated, raced or dropped write against Mindbody's own record: callers of one key take turns in
/// this process, find by the key, write only when nothing is found, and after a refusal / transport failure find
/// again. Nothing is stored that outlives a request except the (reference-counted) turn.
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
                catch (StudioException ex) when (ex.FromProvider)
                {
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
