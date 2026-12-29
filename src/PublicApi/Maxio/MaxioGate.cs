using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Process-wide concurrency control for Maxio traffic: a cap on concurrent calls and a fixed set of
/// hash-picked locks so two copies of the same write take turns. Nothing is kept per user or per key.
/// </summary>
public sealed class MaxioGate
{
    public const int MaxConcurrentCalls = 4;

    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    public SemaphoreSlim Calls { get; } = new(MaxConcurrentCalls, MaxConcurrentCalls);

    public async Task<T> TakeTurnAsync<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }
}
