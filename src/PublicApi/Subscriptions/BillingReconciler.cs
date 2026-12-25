using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class BillingReconciler : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<BillingReconciler> _log;
    public BillingReconciler(IServiceScopeFactory scopes, ILogger<BillingReconciler> log) => (_scopes, _log) = (scopes, log);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<SubscriptionService>().ReconcilePending(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogError("Billing reconciliation failed: {ErrorType}", ex.GetType().Name); }
        }
    }
}
