using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingReconciliationService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<BillingReconciliationService> _logger;
    public BillingReconciliationService(IServiceScopeFactory scopes, ILogger<BillingReconciliationService> logger) => (_scopes, _logger) = (scopes, logger);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { using var scope = _scopes.CreateScope(); await scope.ServiceProvider.GetRequiredService<SubscriptionService>().ReconcilePending(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { _logger.LogWarning("Billing reconciliation failed: {ErrorType}", ex.GetType().Name); }
        }
    }
}
