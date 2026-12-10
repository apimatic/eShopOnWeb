using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A refusal the app answers with a status and a reason (4xx where the request cannot be carried out).</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner) => StatusCode = statusCode;
}

/// <summary>
/// One intent, one provider write: callers of one key take turns in this process; the provider's own record
/// (found by the key) settles repeats, races across instances and dropped calls. No state outlives a request.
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
                // refused, taken, in progress, transport failure or timeout: the provider's record decides
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }
}
