using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Process-wide cap on concurrent requests to Maxio (Maxio allows a small number of concurrent requests per site;
/// business rule <c>every-request.23</c>). One instance for the app.
/// </summary>
public sealed class MaxioConcurrencyGate
{
    public const int MaxConcurrentRequests = 4;

    internal SemaphoreSlim Semaphore { get; } = new(MaxConcurrentRequests, MaxConcurrentRequests);
}

/// <summary>Chained onto the SDK's named HttpClient: every attempt waits for a slot in <see cref="MaxioConcurrencyGate"/>.</summary>
public sealed class MaxioConcurrencyLimitHandler : DelegatingHandler
{
    private readonly MaxioConcurrencyGate _gate;

    public MaxioConcurrencyLimitHandler(MaxioConcurrencyGate gate) => _gate = gate;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _gate.Semaphore.WaitAsync(cancellationToken);
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            _gate.Semaphore.Release();
        }
    }
}

/// <summary>
/// Makes two concurrent copies of the same write take turns. A fixed set of locks picked by the key's hash: nothing is
/// allocated per user or per key, so nothing is left behind. In-process only — a multi-instance deployment needs a
/// shared lock instead.
/// </summary>
public sealed class KeyedTurns
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> TakeAsync<T>(string key, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await work();
        }
        finally
        {
            gate.Release();
        }
    }
}
