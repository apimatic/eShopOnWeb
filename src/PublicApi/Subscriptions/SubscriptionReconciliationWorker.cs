using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionReconciliationWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SubscriptionReconciliationWorker> _log;
    public SubscriptionReconciliationWorker(IServiceScopeFactory scopes, ILogger<SubscriptionReconciliationWorker> log) => (_scopes, _log) = (scopes, log);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<SubscriptionService>().ReconcilePending();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError("Billing reconciliation could not run: {ErrorType}", ex.GetType().Name);
            }
        }
    }
}
