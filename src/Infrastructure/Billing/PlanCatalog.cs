using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal record BillingSite(int Id, string Currency, string Family, CollectionMethod Collection);

internal sealed class PlanCatalog(MaxioAdvancedBillingClient client, MaxioSettings settings, bool sandboxOnly)
{
    public async Task<BillingSite> SiteAsync(CancellationToken ct)
    {
        var site = (await client.Sites.ReadSite(cancellationToken: ct)).Site;
        if (site?.Id is not > 0 || string.IsNullOrWhiteSpace(site.Currency) || (sandboxOnly && site.Test != true))
            throw new BillingException(BillingError.InvalidResponse);
        return new(site.Id.Value, site.Currency, settings.ProductFamilyHandle,
            site.RelationshipInvoicingEnabled == false ? CollectionMethod.Invoice : CollectionMethod.Remittance);
    }

    public async Task RequireOfferedAsync(BillingSite site, string handle, CancellationToken ct)
    {
        var offers = await ListOfferedAsync(site, ct);
        if (offers.IsPartial) throw new BillingException(BillingError.Unavailable);
        if (!offers.Plans.Any(p => p.ProductHandle == handle)) throw new BillingException(BillingError.InvalidPlan);
    }

    public async Task<PlanList> ListOfferedAsync(BillingSite site, CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var seen = new HashSet<int>();
        var handles = new HashSet<string>();
        for (int page = 1; page <= 50; page++)
        {
            var rows = await client.Products.ListProducts(new() { Page = page, PerPage = 200, IncludeArchived = false },
                cancellationToken: ct);
            if (rows.Count == 0) return new(plans, false);
            var before = seen.Count;
            foreach (var row in rows)
            {
                var p = row?.Product;
                if (p?.Id is not > 0) throw new BillingException(BillingError.InvalidResponse);
                if (!seen.Add(p.Id.Value) || string.IsNullOrWhiteSpace(p.Handle)) continue;
                if (!handles.Add(p.Handle)) throw new BillingException(BillingError.InvalidResponse);
                if (p.ProductFamily?.Handle != site.Family || p.ArchivedAt != null || p.RequireCreditCard != false ||
                    p.RequireShippingAddress == true || string.IsNullOrWhiteSpace(p.Name) || p.PriceInCents is not >= 0 ||
                    p.Interval is not > 0 || p.IntervalUnit?.IsKnownValue() != true) continue;

                plans.Add(new(p.Handle, p.Name, p.PriceInCents.Value, site.Currency, p.Interval.Value, p.IntervalUnit.Value));
            }
            if (seen.Count == before) break;
        }
        return new(plans, true);
    }
}
