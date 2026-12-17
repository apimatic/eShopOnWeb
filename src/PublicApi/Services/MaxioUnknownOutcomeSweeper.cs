using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.PublicApi.Services;

namespace Microsoft.eShopWeb.PublicApi.Services;

public sealed class MaxioUnknownOutcomeSweeper : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<MaxioUnknownOutcomeSweeper> _logger;

    public MaxioUnknownOutcomeSweeper(
        IServiceScopeFactory scopeFactory,
        ILogger<MaxioUnknownOutcomeSweeper> logger)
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
                using var scope = _scopeFactory.CreateScope();
                var customerService = scope.ServiceProvider.GetRequiredService<MaxioCustomerService>();
                var subscriptionService = scope.ServiceProvider.GetRequiredService<MaxioSubscriptionService>();

                await customerService.SweepUnknownAsync(stoppingToken);
                await subscriptionService.SweepUnknownAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Maxio unknown-outcome sweep failed.");
            }

            try
            {
                await Task.Delay(SweepInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
