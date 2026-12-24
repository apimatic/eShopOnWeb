using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingRecoveryWorker(IServiceScopeFactory scopes, ILogger<BillingRecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            for (var i = 0; i < 50 && !stoppingToken.IsCancellationRequested; i++)
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                budget.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var recovery = scope.ServiceProvider.GetRequiredService<IBillingRecovery>();
                    if (!await recovery.CheckNextAsync(budget.Token)) break;
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError("Billing reconciliation deferred ({Failure})", ex.GetType().Name);
                    break;
                }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
