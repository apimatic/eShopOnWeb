using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

// Check unresolved writes after the request budget has elapsed, including after a process restart.
internal sealed class BillingReconciliation(IServiceScopeFactory scopes, ILogger<BillingReconciliation> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        string? after = null;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
                var site = scope.ServiceProvider.GetRequiredService<BillingClaims>().Site;
                var cutoff = DateTimeOffset.UtcNow.AddMinutes(-1);
                // Advance past unresolved rows so a failing lookup cannot starve the rest.
                var pending = await db.BillingClaims
                    .Where(c => c.Site == site && c.ProviderId == null && c.ClaimedAt < cutoff)
                    .Where(c => after == null || string.Compare(c.Reference, after) > 0)
                    .OrderBy(c => c.Reference).Take(25).ToListAsync(stoppingToken);
                foreach (var claim in pending)
                {
                    after = claim.Reference;
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    budget.CancelAfter(TimeSpan.FromSeconds(15));
                    var service = scope.ServiceProvider.GetRequiredService<SubscriptionService>();
                    claim.ProviderId = await service.ResolveClaimAsync(claim, budget.Token);
                    // Only a successful lookup showing absence can release an abandoned reservation.
                    if (claim.ProviderId == null && claim.ClaimedAt < DateTimeOffset.UtcNow.AddHours(-24))
                        db.Remove(claim);
                    await db.SaveChangesAsync(budget.Token);
                }
                if (pending.Count < 25)
                    after = null;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Billing reconciliation interrupted by {Type}", ex.GetType().Name);
            }
        }
    }
}
