using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public interface IBillingRecovery
{
    Task SweepAsync(CancellationToken ct);
}

internal sealed class BillingRecovery(BillingClaimStore store, PlanCatalog catalog, MaxioAccounts accounts,
    SubscriptionService service, ILogger<BillingRecovery> logger) : IBillingRecovery
{
    public async Task SweepAsync(CancellationToken ct)
    {
        foreach (var claim in await store.DueAsync(ct))
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var token = budget.Token;
                var site = await catalog.SiteAsync(token);
                // Version-checked lease. Back off even for a retired site so it cannot starve the queue.
                await store.RecordAsync(claim, null, token);
                if (claim.SiteId != site.Id || claim.FamilyHandle != site.Family) continue;
                int? id;
                if (claim.CustomerId == null)
                {
                    id = await accounts.CustomerAsync(claim.Reference, token);
                    if (id != null)
                    {
                        // A customer commit alone doesn't fulfill the requested signup.
                        try
                        {
                            await catalog.RequireOfferedAsync(site, claim.ProductHandle, token);
                            await service.EnrollAsync(site, claim, id.Value, token, token);
                        }
                        catch (BillingException ex) when (ex.Error is BillingError.InvalidPlan or BillingError.Rejected)
                        {
                            // The customer exists, but this registration was refused. Do not auto-submit again.
                            logger.LogWarning("Recovered customer; enrollment refused: {Reason}", ex.Error);
                        }
                    }
                }
                else
                {
                    id = (await accounts.FindAsync(claim, token))?.SubscriptionId;
                }
                if (id != null) await store.RecordAsync(claim, id, token);
                else logger.LogWarning("Billing outcome still unknown after {Checks} checks", claim.Checks);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError("Billing recovery failed: {Failure}, check {Checks}", ex.GetType().Name, claim.Checks);
            }
        }
    }
}
