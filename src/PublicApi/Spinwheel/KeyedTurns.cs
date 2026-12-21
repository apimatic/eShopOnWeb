using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Callers of one key take turns inside this process (a repeat of the same request waits for the first
/// one, then sees its outcome at Spinwheel). Nothing outlives the request: an entry is dropped as soon as
/// its last caller leaves, so the map does not grow over a weeks-long process lifetime and no stale claim
/// can turn a later request away.
/// </summary>
public sealed class KeyedTurns
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        Turn turn;
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out turn!))
            {
                turn = new Turn();
                _turns[key] = turn;
            }
            turn.Users++;
        }

        try
        {
            await turn.Gate.WaitAsync(cancellationToken);
            try
            {
                return await work();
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
                if (--turn.Users == 0)
                {
                    _turns.Remove(key);
                }
            }
        }
    }
}
