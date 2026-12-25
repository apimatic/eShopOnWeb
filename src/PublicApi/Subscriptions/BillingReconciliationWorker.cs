using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class BillingReconciliationWorker(IServiceScopeFactory scopes, ILogger<BillingReconciliationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await SweepAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("Billing reconciliation sweep did not complete ({ErrorType}).", ex.GetType().Name); }
        }
    }

    private async Task SweepAsync(CancellationToken stoppingToken)
    {
        using var scope = scopes.CreateScope();
        var claims = scope.ServiceProvider.GetRequiredService<BillingClaimStore>();
        var gateway = scope.ServiceProvider.GetRequiredService<MaxioBillingGateway>();
        var billing = scope.ServiceProvider.GetRequiredService<SubscriptionBilling>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var due = await claims.DueAsync(deadline.Token);
        if (due.Count == 0) return;
        await gateway.VerifySiteAsync(deadline.Token);
        foreach (var claim in due)
        {
            if (deadline.IsCancellationRequested) return;
            try { await billing.ReconcileClaimAsync(claim, deadline.Token); }
            catch (BillingFailure failure)
            {
                logger.LogWarning("A billing claim could not be reconciled; upstream status: {UpstreamStatus}", failure.UpstreamStatus);
                await claims.DeferAsync(claim, deadline.Token);
            }
            if (DateTimeOffset.UtcNow - claim.CreatedAt > TimeSpan.FromDays(1) && claim.ProviderId is null)
                logger.LogWarning("Billing claim {ClaimReference} has an unresolved outcome older than 24 hours.", claim.Reference);
        }
    }
}
