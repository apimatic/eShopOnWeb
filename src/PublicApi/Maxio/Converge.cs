using System;
using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settles repeats, races and dropped calls against the provider's own record: callers of one key take
/// turns in-process, find first, write, and on a refusal/transport failure find again.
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
            catch (Exception ex) when (ex is SdkConnectionException || ex is BillingException { Retryable: true })
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }
}

/// <summary>An error the app answers with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    /// <summary>True when the provider refused or the outcome is unknown, so a re-find may show the write landed.</summary>
    public bool Retryable { get; init; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
