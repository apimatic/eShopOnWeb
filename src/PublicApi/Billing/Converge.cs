using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An error the endpoint turns into a 4xx/5xx answer with a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

/// <summary>
/// Settles repeats and dropped calls against Maxio's own record: callers of one key take turns in this process,
/// find first, write, and after a refusal or a dropped call find again. No state outlives the request.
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
            catch (BillingException)
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }
}
