using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Settles claims left Unknown (a lost connection, a crashed instance) by re-reading Mindbody, once a minute.</summary>
public sealed class StudioClaimSweeper : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly StudioClaims _claims;
    private readonly ILogger<StudioClaimSweeper> _logger;

    public StudioClaimSweeper(IServiceScopeFactory scopes, StudioClaims claims, ILogger<StudioClaimSweeper> logger)
    {
        _scopes = scopes;
        _claims = claims;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
            catch (OperationCanceledException) { return; }

            try
            {
                var rows = await _claims.UnsettledAsync(stoppingToken);
                foreach (var row in rows)
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    budget.CancelAfter(StudioHttp.Budget);
                    using var scope = _scopes.CreateScope();
                    var studio = scope.ServiceProvider.GetRequiredService<StudioService>();
                    try { await _claims.SettleAsync(row, studio.ReconcileAsync, budget.Token); }
                    catch (StudioException) { /* still unreadable: stays Unknown, tried again next minute */ }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Studio claim sweep failed.");
            }
        }
    }
}
