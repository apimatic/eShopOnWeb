using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingReconciler(IServiceScopeFactory scopes, IOptions<MaxioSettings> settings,
    ILogger<BillingReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Value.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await SweepAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("Billing reconciliation scan failed ({ErrorType})", ex.GetType().Name); }
        }
    }

    private async Task SweepAsync(CancellationToken stoppingToken)
    {
        using var scope = scopes.CreateScope();
        using var scan = BillingDeadline.Start(stoppingToken);
        var store = scope.ServiceProvider.GetRequiredService<BillingClaimStore>();
        // Avoid polling Maxio when the database has no work for this app.
        if (!await store.HasDueAsync(scan.Token)) return;
        var site = await scope.ServiceProvider.GetRequiredService<MaxioGateway>().ReadSiteAsync(scan.Token);
        var batch = await store.DueAsync(site.Name, scan.Token);
        foreach (var claim in batch)
        {
            using var item = BillingDeadline.Start(stoppingToken);
            using var work = scopes.CreateScope();
            var services = work.ServiceProvider;
            try
            {
                var itemStore = services.GetRequiredService<BillingClaimStore>();
                if (!await itemStore.DeferAsync(claim, item.Token)) continue;
                var user = claim.Dispatched ? null : await services.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(claim.UserId);
                await services.GetRequiredService<SubscriptionBilling>().ResumeAsync(site, claim, user, item.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("Billing enrollment is still unreconciled ({ErrorType})", ex.GetType().Name); }
        }
    }
}
