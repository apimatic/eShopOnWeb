using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Settles a repeat, a race or a dropped call against Maxio's own record: callers of one key take turns in this
/// process, then find by the key, else write, and after a refusal / transport failure find again.
/// Nothing is stored that can outlive the request.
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
            catch (BillingException ex) when (ex.StatusCode != 401 && ex.StatusCode != 403)
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }

    /// <summary>Serialises transitions on one key (e.g. one subscription) inside this process.</summary>
    public async Task<T> Turn<T>(string key, Func<Task<T>> body, CancellationToken ct)
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try { return await body(); }
        finally { turn.Release(); }
    }
}

/// <summary>A failure the app can describe to its caller as a 4xx/5xx with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
