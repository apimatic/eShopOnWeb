using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioBillingReconciliationService : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<MaxioBillingReconciliationService> _logger;

    public MaxioBillingReconciliationService(
        IServiceScopeFactory scopeFactory,
        ILogger<MaxioBillingReconciliationService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(SweepInterval, stoppingToken);
                using var scope = _scopeFactory.CreateScope();
                var billingService = scope.ServiceProvider.GetRequiredService<ISubscriptionBillingService>();
                await billingService.ReconcilePendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "The Maxio pending-write reconciliation sweep failed. ExceptionType={ExceptionType}",
                    ex.GetType().Name);
            }
        }
    }
}
