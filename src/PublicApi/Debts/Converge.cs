using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Debts;

/// <summary>
/// One instance for the app. Callers of one key take turns inside this process; Spinwheel's own record settles
/// everything else (other instances, restarts, dropped calls). Nothing is stored that could go stale: a turn
/// lives only while someone holds or waits for it, so the table does not grow over a weeks-long run.
/// </summary>
public sealed class Converge
{
    private readonly Dictionary<string, Turn> _turns = new();

    /// <summary>Waits for this process's turn on <paramref name="key"/>; dispose the result to hand it on.</summary>
    public async Task<IDisposable> TakeTurnAsync(string key, CancellationToken ct)
    {
        Turn turn;
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out turn!))
            {
                turn = new Turn(this, key);
                _turns[key] = turn;
            }
            turn.Users++;
        }

        try
        {
            await turn.Gate.WaitAsync(ct);
        }
        catch
        {
            Leave(turn);
            throw;
        }
        return turn.Holder();
    }

    /// <summary>
    /// find by the key → a record found is the success; else write → on a refusal or an unknown outcome
    /// (<paramref name="mayHaveLanded"/>), find again and answer with what Spinwheel holds. The error stands only
    /// when that find comes back empty.
    /// </summary>
    public async Task<T> Once<T>(string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        Func<Exception, bool> mayHaveLanded,
        CancellationToken ct) where T : class
    {
        using (await TakeTurnAsync(key, ct))
        {
            if (await find(ct) is { } done) return done;
            try
            {
                return await write(ct);
            }
            catch (Exception ex) when (mayHaveLanded(ex))
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
    }

    private void Leave(Turn turn)
    {
        lock (_turns)
        {
            turn.Users--;
            if (turn.Users == 0)
            {
                _turns.Remove(turn.Key);
                turn.Gate.Dispose();
            }
        }
    }

    private sealed class Turn
    {
        private readonly Converge _owner;

        public Turn(Converge owner, string key)
        {
            _owner = owner;
            Key = key;
        }

        public string Key { get; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users { get; set; }

        public IDisposable Holder() => new Releaser(this);

        private sealed class Releaser : IDisposable
        {
            private Turn? _turn;
            public Releaser(Turn turn) => _turn = turn;

            public void Dispose()
            {
                var turn = Interlocked.Exchange(ref _turn, null);
                if (turn is null) return;
                turn.Gate.Release();
                turn._owner.Leave(turn);
            }
        }
    }
}
