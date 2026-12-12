using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Periodically settles claims left Unknown (a write whose outcome could not be confirmed) or Pending
/// past <see cref="SubscriptionBillingService.StaleClaimAge"/> (a request that crashed mid-write), by
/// re-reading Maxio by the reference that was sent.
/// </summary>
public sealed class BillingClaimReconciler : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<BillingClaimReconciler> _logger;

    public BillingClaimReconciler(IServiceScopeFactory scopeFactory, TimeProvider clock, ILogger<BillingClaimReconciler> logger)
    {
        _scopeFactory = scopeFactory;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, _clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Billing claim sweep failed; it will run again in {Interval}.", Interval);
            }
        }
    }

    /// <summary>One sweep over every unsettled claim. Public so tests and operators can trigger it.</summary>
    public async Task SweepAsync(CancellationToken stoppingToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IBillingClaimStore>();
        var settler = scope.ServiceProvider.GetRequiredService<BillingClaimSettler>();
        var staleBefore = _clock.GetUtcNow() - SubscriptionBillingService.StaleClaimAge;

        foreach (var link in await store.ListUnsettledCustomerLinksAsync(staleBefore, stoppingToken))
        {
            await settler.SettleCustomerLinkAsync(link, stoppingToken);
        }

        foreach (var claim in await store.ListUnsettledSubscriptionClaimsAsync(staleBefore, stoppingToken))
        {
            await settler.SettleSubscriptionClaimAsync(claim, stoppingToken);
        }
    }
}
