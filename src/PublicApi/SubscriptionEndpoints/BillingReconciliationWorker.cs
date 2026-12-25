using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingReconciliationWorker(IServiceScopeFactory services,
    ILogger<BillingReconciliationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var claims = scope.ServiceProvider.GetRequiredService<BillingClaims>();
                var billing = scope.ServiceProvider.GetRequiredService<SubscriptionBilling>();
                foreach (var claim in await claims.DueAsync(stoppingToken))
                    await billing.ReconcileAsync(claim, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Maxio reconciliation batch failed ({Failure})", ex.GetType().Name);
            }
        }
    }
}
