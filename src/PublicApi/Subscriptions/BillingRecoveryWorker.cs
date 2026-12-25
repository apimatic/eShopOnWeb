using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Only reads the provider: an expired lease never grants permission to repeat a write.</summary>
public sealed class BillingRecoveryWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<BillingRecoveryWorker> _logger;
    private readonly IHostEnvironment? _environment;
    public BillingRecoveryWorker(IServiceScopeFactory scopes, ILogger<BillingRecoveryWorker> logger, IHostEnvironment? environment = null)
    {
        _scopes = scopes;
        _logger = logger;
        _environment = environment;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning("Billing recovery sweep failed ({ErrorType}).", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
        }
    }

    public async Task SweepAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var billing = scope.ServiceProvider.GetRequiredService<IMaxioBilling>();
        var now = DateTimeOffset.UtcNow;
        var claims = await db.BillingClaims
            .Where(x => x.State != BillingClaimStore.Complete && x.CreatedAt < now.AddSeconds(-30) &&
                        (x.LeaseUntil == null || x.LeaseUntil < now))
            .OrderBy(x => x.CreatedAt).Take(50).ToListAsync(ct);
        if (claims.Count > 0 && _environment is not null && !_environment.IsProduction())
        {
            using var siteDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            siteDeadline.CancelAfter(TimeSpan.FromSeconds(20));
            var site = await billing.GetSiteAsync(siteDeadline.Token);
            if (site.Test != true) throw new InvalidOperationException("The recovery site is not a verified sandbox.");
        }
        foreach (var claim in claims)
        {
            claim.LeaseToken = Guid.NewGuid().ToString("N");
            claim.LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(1);
            claim.Version++;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(claim).State = EntityState.Detached;
                continue;
            }

            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                if (claim.Kind == BillingClaimStore.CustomerKind)
                {
                    var found = await billing.FindCustomerAsync(claim.Reference, deadline.Token);
                    if (found is not null && found.Id > 0 && found.Reference == claim.Reference)
                    {
                        claim.ProviderId = found.Id;
                        claim.State = BillingClaimStore.Complete;
                    }
                }
                else if (claim.Kind == BillingClaimStore.SubscriptionKind)
                {
                    var customer = await db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(
                        x => x.UserId == claim.UserId && x.Kind == BillingClaimStore.CustomerKind && x.ProductHandle == "", deadline.Token);
                    if (customer?.State == BillingClaimStore.Complete && customer.ProviderId is int customerId)
                    {
                        var found = await billing.FindSubscriptionAsync(claim.Reference, deadline.Token);
                        if (SubscriptionService.Matches(found, claim, customerId))
                        {
                            claim.ProviderId = found!.Id;
                            claim.State = BillingClaimStore.Complete;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // Missing, malformed, unavailable and uncertain reads never reopen a claim.
                _logger.LogWarning("Billing outcome remains unresolved ({ErrorType}).", ex.GetType().Name);
            }
            claim.LeaseToken = null;
            // Back off unresolved claims so an old missing reference cannot starve newer work.
            claim.LeaseUntil = claim.State == BillingClaimStore.Complete ? null : DateTimeOffset.UtcNow.AddMinutes(5);
            if (claim.State != BillingClaimStore.Complete && claim.CreatedAt < DateTimeOffset.UtcNow.AddDays(-1))
                _logger.LogWarning("A billing outcome has remained unresolved for over one day and needs investigation.");
            claim.Version++;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException)
            {
                // A newer version fences out this worker's stale result.
                db.Entry(claim).State = EntityState.Detached;
            }
        }
    }
}
