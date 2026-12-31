using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Settles creates whose outcome was left open, for shoppers who do not come back to try again.
/// </summary>
public class BillingClaimSweeper : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly BillingTimings _timings;
    private readonly ILogger<BillingClaimSweeper> _logger;

    public BillingClaimSweeper(IServiceScopeFactory scopeFactory, BillingTimings timings, ILogger<BillingClaimSweeper> logger)
    {
        _scopeFactory = scopeFactory;
        _timings = timings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_timings.SweepInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ISubscriptionService>().SettleClaimsAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // An exception escaping a background service stops the host.
                _logger.LogError(ex, "Settling billing claims failed; it will be tried again.");
            }
        }
    }
}
