using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Rechecks durable claims; a lookup miss never triggers another provider write.</summary>
public sealed class SubscriptionRecoveryWorker(IServiceScopeFactory scopes, ILogger<SubscriptionRecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
                var service = scope.ServiceProvider.GetRequiredService<SubscriptionService>();
                var cutoff = DateTimeOffset.UtcNow.AddMinutes(-2);
                var claims = await db.SubscriptionClaims.Where(x => x.State != "Complete" && x.UpdatedAt < cutoff)
                    .OrderBy(x => x.UpdatedAt).Take(100).ToListAsync(stoppingToken);
                foreach (var claim in claims)
                {
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        timeout.CancelAfter(TimeSpan.FromSeconds(10));
                        await service.Reconcile(claim, timeout.Token);
                        if (claim.State != "Complete") { claim.UpdatedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(stoppingToken); }
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        logger.LogWarning("Billing recovery deferred ({FailureType}).", ex.GetType().Name);
                        // Move failures behind other pending work instead of starving the queue.
                        try { claim.UpdatedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(stoppingToken); }
                        catch (Exception saveError) { logger.LogWarning("Billing recovery state could not be saved ({FailureType}).", saveError.GetType().Name); db.Entry(claim).State = EntityState.Detached; }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogWarning("Billing recovery sweep failed ({FailureType}).", ex.GetType().Name); }
        }
    }
}
