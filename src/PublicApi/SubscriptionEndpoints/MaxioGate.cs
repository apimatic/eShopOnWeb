using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Process-wide cap on concurrent Maxio calls (the sandbox allows few) and the home of the
/// whole-call budget.
/// </summary>
public sealed class MaxioGate
{
    private readonly SemaphoreSlim _slots = new(4, 4);
    public TimeSpan Budget { get; }

    public MaxioGate(IOptions<MaxioSettings> settings)
    {
        Budget = settings.Value.CallBudget;
    }

    public async Task<T> Run<T>(Func<Task<T>> call, CancellationToken ct)
    {
        await _slots.WaitAsync(ct);
        try { return await call(); }
        finally { _slots.Release(); }
    }

    /// <summary>A read follows the caller's cancellation; a write runs on the budget alone so a hang-up cannot cut it.</summary>
    public CancellationTokenSource Budgeted(CancellationToken ct, bool write)
    {
        var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }
}
