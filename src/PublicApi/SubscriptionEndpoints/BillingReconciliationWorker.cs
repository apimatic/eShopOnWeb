using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingReconciliationWorker(MaxioBillingGateway gateway, BillingClaimStore claims,
    ILogger<BillingReconciliationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await ReconcileDueAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("Billing reconciliation pass did not finish ({FailureKind})", ex.GetType().Name);
            }
        }
    }

    internal async Task ReconcileDueAsync(CancellationToken stoppingToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = budget.Token;
        var site = await gateway.ReadSiteAsync(ct);
        foreach (var claim in await claims.GetDueAsync(site.Id, ct))
        {
            int? id = null;
            try
            {
                id = claim.CustomerId is { } customerId && claim.ProductHandle is { } handle
                    ? (await gateway.LookupEnrollmentAsync(customerId, handle, claim.Reference, ct))?.SubscriptionId
                    : await gateway.LookupCustomerAsync(claim.Reference, ct);
            }
            catch (BillingFailure ex)
            {
                logger.LogWarning("Billing claim reconciliation failed ({FailureCode})", ex.Code);
            }
            await claims.UpdateAsync(claim, id, release: false, ct);
            if (id is null && DateTimeOffset.UtcNow - claim.CreatedAt > TimeSpan.FromMinutes(10))
                logger.LogWarning("A billing claim remains unresolved after 10 minutes; manual verification may be needed");
        }
    }
}
