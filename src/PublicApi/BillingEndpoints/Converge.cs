using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Settles a repeated, raced or dropped write against the provider's own record:
/// callers of one key take turns; find; else write; on a refusal / unknown outcome find again.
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
            catch (BillingException ex) when (ex.Status is >= 400 and < 500 || ex.OutcomeUnknown)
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
