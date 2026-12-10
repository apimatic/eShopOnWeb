using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// One intent, one provider write. Callers of one key take turns inside this process; the studio's own
/// record settles the rest (other instances, restarts, dropped calls). Nothing here outlives a request.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done) return done;
            try { return await write(ct); }
            catch (StudioException ex) when (ex.OutcomeUnknown || ex.Status is >= 400 and < 500)
            {
                // the write may have landed, or the key is taken: answer with what the studio holds
                if (await find(CancellationToken.None) is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }
}
