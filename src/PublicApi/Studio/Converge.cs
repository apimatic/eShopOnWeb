using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Settles repeats, races and dropped calls against the provider's own record: callers of one key take
/// turns in this process; find by key -> write -> on a refusal/transport failure find again.
/// Nothing is stored that could go stale.
/// </summary>
public sealed class Converge
{
    // Striped turns: bounded memory for a process that runs for weeks; unrelated keys may share a turn.
    private readonly SemaphoreSlim[] _turns = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_turns.Length];
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done) return done;
            try
            {
                return await write(ct);
            }
            catch (StudioException ex) when (ex.OutcomeUnknown)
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
}
