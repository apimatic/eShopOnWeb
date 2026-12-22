using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// The one home of the total-time budget for Maxio SDK calls. Every SDK call — including
/// reconciliation re-reads — runs through here, so each is handed a CancellationTokenSource with a
/// 60-second budget linked to the caller's token: wall-clock time is bounded regardless of the
/// SDK's retry posture, and a disconnected client's token cuts the call cleanly. The per-attempt
/// bound (15 s) is set on the client options in Program.cs; this budget covers the whole call.
/// </summary>
public sealed class MaxioCallRunner
{
    private static readonly TimeSpan TotalCallBudget = TimeSpan.FromSeconds(60);

    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TotalCallBudget);
        return await call(cts.Token);
    }
}