using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public interface IBillingReconciler
{
    Task RunAsync(CancellationToken ct);
}

internal sealed class BillingReconciler(BillingClaimStore store, SubscriptionBilling billing,
    ILogger<BillingReconciler> logger) : IBillingReconciler
{
    public async Task RunAsync(CancellationToken ct)
    {
        foreach (var claim in await store.DueAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try { await billing.ReconcileAsync(claim, ct); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Billing reconciliation deferred: {Failure}", e.GetType().Name);
            }
        }
    }
}
