using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles a repeat, a race or a dropped call against the provider's own record. Callers of one key take turns
/// inside the process: find by the key (a record found is the success), else write, and on a refusal or a
/// transport failure find again. Nothing is stored that could outlive the request.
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
            catch (BillingException)
            {
                // exists, taken, in progress, or the write landed while the connection died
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

/// <summary>
/// Callers of one key that arrive while the operation is in flight share its single result.
/// </summary>
public sealed class SingleFlight
{
    private readonly ConcurrentDictionary<string, Lazy<Task<object>>> _inFlight = new();

    public async Task<T> Run<T>(string key, Func<Task<T>> work) where T : class
    {
        var created = new Lazy<Task<object>>(async () => (await work())!);
        var mine = _inFlight.GetOrAdd(key, created);
        try
        {
            return (T)await mine.Value;
        }
        finally
        {
            if (ReferenceEquals(mine, created))
            {
                _inFlight.TryRemove(new System.Collections.Generic.KeyValuePair<string, Lazy<Task<object>>>(key, created));
            }
        }
    }
}
