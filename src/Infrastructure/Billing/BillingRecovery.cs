using System;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Recovery only ever reads from Maxio. A missed lookup is not proof a write failed.
internal sealed class BillingRecovery(IServiceScopeFactory scopes, TimeProvider clock, ILogger<BillingRecovery> logger) : BackgroundService
{
    private static readonly Meter Meter = new("eShop.Billing");
    private static readonly Counter<int> Recovered = Meter.CreateCounter<int>("billing.recovered");
    private static readonly Histogram<double> Age = Meter.CreateHistogram<double>("billing.pending.age", "s");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            budget.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                using var scope = scopes.CreateScope();
                await RecoverAsync(scope.ServiceProvider.GetRequiredService<BillingClaimStore>(),
                    scope.ServiceProvider.GetRequiredService<MaxioAccounts>(), budget.Token);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Billing reconciliation pass interrupted");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RecoverAsync(BillingClaimStore claims, MaxioAccounts accounts, CancellationToken ct)
    {
        foreach (var claim in await claims.DueAsync(ct))
        {
            int? id = null;
            try
            {
                id = claim.CustomerId == null
                    ? (await accounts.FindCustomerAsync(claim.Reference, ct))?.Id
                    : (await accounts.FindEnrollmentAsync(claim, ct))?.Id;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Could not verify pending billing write");
            }
            await claims.RecordAsync(claim, id, ct);
            var age = clock.GetUtcNow() - claim.CreatedAt;
            Age.Record(age.TotalSeconds);
            if (id.HasValue) Recovered.Add(1);
            else if (age.TotalHours >= 1) logger.LogError("Billing outcome unresolved for {Age} hours", (int)age.TotalHours);
        }
    }
}
