using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Settles repeats, races and dropped calls against the provider's record: callers of one key take
/// turns in this process, an existing record is the success, and after a refused or dropped write the
/// record is looked for again before any error is reported. Nothing is stored that could go stale.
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
            try
            {
                return await write(ct);
            }
            catch (PaymentException ex) when (ex.FromProvider)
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
