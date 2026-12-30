using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Recover interrupted requests by reading Maxio. Never retry a provider write.</summary>
internal sealed class BillingReconciliationService(IServiceScopeFactory scopes,
    ILogger<BillingReconciliationService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var claims = scope.ServiceProvider.GetRequiredService<BillingClaims>();
                var billing = scope.ServiceProvider.GetRequiredService<SubscriptionService>();
                var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
                var now = DateTimeOffset.UtcNow;
                var batch = await claims.Pending.Where(c => c.NextCheck <= now)
                    .OrderBy(c => c.NextCheck).Take(25).ToListAsync(stoppingToken);
                foreach (var claim in batch)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    try
                    {
                        claim.ProviderId = await billing.ReconcileAsync(claim, timeout.Token);
                    }
                    catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning("Billing reconciliation failed with {Kind}", e.GetType().Name);
                    }

                    if (claim.ProviderId == null)
                    {
                        claim.NextCheck = DateTimeOffset.UtcNow.AddMinutes(15);
                        logger.LogWarning("Billing claim {ClaimId} still awaits confirmation", claim.Id);
                    }
                    await db.SaveChangesAsync(stoppingToken);
                }
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Could not process pending billing claims due to {Kind}", e.GetType().Name);
            }
        }
    }
}
