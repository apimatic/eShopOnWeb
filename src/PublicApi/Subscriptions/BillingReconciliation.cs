using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Recovery is read-only at Maxio. Absence after a timeout is not permission to send a second POST.
public sealed class BillingReconciliation(IServiceScopeFactory scopes, ILogger<BillingReconciliation> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CheckPendingAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Billing reconciliation stopped this round ({Failure})", ex.GetType().Name);
            }
        }
    }

    public async Task CheckPendingAsync(CancellationToken token)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppIdentityDbContext>();
        var site = services.GetRequiredService<IOptions<MaxioSettings>>().Value.SiteKey;
        var now = DateTimeOffset.UtcNow;
        var pending = await db.BillingClaims
            .Where(c => c.SiteKey == site && c.ProviderId == null && c.NextCheckAt <= now)
            .OrderBy(c => c.NextCheckAt).Take(20).ToListAsync(token);

        foreach (var claim in pending)
        {
            token.ThrowIfCancellationRequested();
            var billing = services.GetRequiredService<MaxioBilling>();
            try
            {
                claim.ProviderId = claim.CustomerId is int customerId
                    ? (await billing.SubscriptionsAsync(customerId, token))
                        .FirstOrDefault(s => s.Reference == claim.Reference)?.Id
                    : (await billing.FindCustomerAsync(claim.Reference, token))?.Id;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("Unable to reconcile {Reference} ({Failure})", claim.Reference, ex.GetType().Name);
            }

            if (claim.ProviderId == null)
            {
                claim.NextCheckAt = now.AddMinutes(15);
                logger.LogWarning("Billing write {Reference} still needs confirmation", claim.Reference);
            }
            await db.SaveChangesAsync(token);
        }
    }
}
