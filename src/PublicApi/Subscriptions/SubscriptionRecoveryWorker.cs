using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Only reads the provider. A missing record is never permission to repeat a write.</summary>
public sealed class SubscriptionRecoveryWorker(IServiceScopeFactory scopes, ILogger<SubscriptionRecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                budget.CancelAfter(TimeSpan.FromSeconds(20));
                await scope.ServiceProvider.GetRequiredService<SubscriptionService>().ReconcileAsync(budget.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception) { logger.LogWarning("Billing reconciliation did not complete; pending claims remain unchanged."); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
