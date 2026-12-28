using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A provider refusal (4xx/5xx) of a write, already reduced to status + detail.</summary>
public sealed class ProviderRefusalException : Exception
{
    public int Status { get; }
    public ProviderRefusalException(int status, string detail, Exception? inner = null) : base(detail, inner) => Status = status;
}

/// <summary>
/// Settles repeats, races and dropped calls against the provider's own record: callers of one key take turns in-process,
/// find -> write -> on refusal/transport failure/timeout find again. Nothing is stored that could outlive the request.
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
            catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException || ex is ProviderRefusalException)
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }
}

/// <summary>Process-wide cap on in-flight calls to Maxio.</summary>
public sealed class MaxioGate
{
    private readonly SemaphoreSlim _slots = new(4, 4);

    public async Task<T> Run<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await _slots.WaitAsync(ct);
        try { return await call(); }
        finally { _slots.Release(); }
    }
}
