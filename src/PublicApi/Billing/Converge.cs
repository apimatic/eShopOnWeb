using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles a repeated, raced or dropped write against the provider's own record:
/// callers of one key take turns in this process, find by key, write, and on a refusal or
/// transport failure find again. Nothing outlives the request.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(string key, Func<Task<T?>> find, Func<Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            if (await find() is { } done) return done;
            try { return await write(); }
            catch (BillingException ex) when (ex.Retryable)
            {
                if (await find() is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }
}

/// <summary>A failure the endpoint reports to the caller as a 4xx/5xx with a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    /// <summary>True when a re-find may show the write was (or is) carried out: a refusal or an unknown outcome.</summary>
    public bool Retryable { get; }

    public BillingException(int status, string message, bool retryable = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Retryable = retryable;
    }
}
