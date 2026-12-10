using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// One intent, one provider write, success for every caller. Callers of one key take turns in this process;
/// the provider's own record settles everything else (repeats, other instances, dropped calls). Nothing is
/// stored that could go stale.
/// </summary>
public sealed class Converge
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    // Striped turns: bounded memory for a process that runs for weeks.
    private readonly SemaphoreSlim[] _turns = CreateTurns();

    private static SemaphoreSlim[] CreateTurns()
    {
        var t = new SemaphoreSlim[256];
        for (var i = 0; i < t.Length; i++) t[i] = new SemaphoreSlim(1, 1);
        return t;
    }

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken requestAborted) where T : class
    {
        var turn = _turns[(uint)StringComparer.Ordinal.GetHashCode(key) % _turns.Length];
        await turn.WaitAsync(requestAborted);
        try
        {
            // The work runs on its own budget, not on the caller's abort token: a caller that hangs up must
            // not cut a write the provider is already carrying out; its retry then finds the record.
            using var b = new CancellationTokenSource(Budget);
            if (await find(b.Token) is { } done) return done;
            try { return await write(b.Token); }
            catch (Exception ex) when (Ambiguous(ex))
            {
                using var b2 = new CancellationTokenSource(Budget);
                if (await find(b2.Token) is { } landed) return landed; // exists, taken, in progress, or it landed
                throw;                                                  // a real refusal: nothing holds the key
            }
        }
        finally { turn.Release(); }
    }

    // A refusal, a transport failure or a timeout: the write may or may not have landed.
    private static bool Ambiguous(Exception ex) =>
        ex is SdkConnectionException || ex is ApiException || ex is OperationCanceledException;
}
