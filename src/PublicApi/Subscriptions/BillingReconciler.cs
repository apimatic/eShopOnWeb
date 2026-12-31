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

public sealed class BillingReconciler : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<BillingReconciler> _logger;
    public BillingReconciler(IServiceScopeFactory scopes, ILogger<BillingReconciler> logger) => (_scopes, _logger) = (scopes, logger);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
                var billing = scope.ServiceProvider.GetRequiredService<SubscriptionService>();
                string? after = null;
                while (!stoppingToken.IsCancellationRequested)
                {
                    var claims = await db.BillingWriteClaims.Where(x => !x.Completed && (after == null || x.Key.CompareTo(after) > 0))
                        .OrderBy(x => x.Key).Take(100).ToListAsync(stoppingToken);
                    if (claims.Count == 0) break;
                    after = claims[^1].Key;
                    foreach (var claim in claims)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        deadline.CancelAfter(TimeSpan.FromSeconds(15));
                        try
                        {
                            var subscription = claim.Kind == "subscription" ? await billing.FindSubscriptionAsync(claim.Reference, deadline.Token) : null;
                            var found = claim.Kind == "customer"
                                ? await billing.FindCustomerAsync(claim.Reference, deadline.Token) != null
                                : subscription != null && SubscriptionService.IsSettled(subscription);
                            if (found) { claim.Completed = true; await db.SaveChangesAsync(stoppingToken); }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                        { _logger.LogWarning("Could not reconcile a pending billing write."); }
                    }
                    db.ChangeTracker.Clear();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            { _logger.LogWarning("Could not load pending billing writes for reconciliation."); }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
