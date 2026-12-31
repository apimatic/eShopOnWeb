using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Runs the <see cref="BillingClaimSweeper"/> on a timer. Safe on several hosts at once: every change to a claim
/// is refused if another host made one first.
/// </summary>
public class BillingClaimSweepService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly BillingTimings _timings;
    private readonly TimeProvider _clock;
    private readonly ILogger<BillingClaimSweepService> _logger;

    public BillingClaimSweepService(IServiceScopeFactory scopes, BillingTimings timings, TimeProvider clock,
        ILogger<BillingClaimSweepService> logger)
    {
        _scopes = scopes;
        _timings = timings;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_timings.SweepInterval, _clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<BillingClaimSweeper>().SweepAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // One failed pass must not end the sweeping, or stop the host.
                _logger.LogError(ex, "Settling billing claims failed; retrying in {Interval}", _timings.SweepInterval);
            }
        }
    }
}
