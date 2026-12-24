using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class PlanCatalog(MaxioAdvancedBillingClient client, MaxioSettings settings)
{
    public async Task<PlanListResponse> ListAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new Dictionary<string, SubscriptionPlan>(StringComparer.Ordinal);
        var seenPages = new HashSet<string>(StringComparer.Ordinal);
        var truncated = true;
        for (int page = 1; page <= 50; page++)
        {
            var products = await client.Products.ListProducts(new()
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct);
            if (!seenPages.Add(string.Join('\0', products.Select(item => item?.Product?.Handle)))) break;
            foreach (var item in products)
            {
                var p = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (p.ProductFamily?.Handle != settings.ProductFamilyHandle || p.ArchivedAt != null ||
                    p.RequireCreditCard == true || p.RequireBillingAddress == true || p.RequireShippingAddress == true ||
                    p.IntervalUnit?.IsKnownValue() != true || Project(p) is not { } plan) continue;
                if (!plans.TryAdd(plan.Handle, plan))
                    throw new BillingException(BillingFailure.CatalogIncomplete);
            }
            // Count the raw provider page, not just offers in our family.
            if (products.Count < pageSize)
            {
                truncated = false;
                break;
            }
        }
        return new(plans.Values.OrderBy(p => p.Handle, StringComparer.Ordinal).ToArray(), truncated);
    }

    public async Task<SubscriptionPlan> RequireOfferedAsync(string handle, CancellationToken ct)
    {
        var offers = await ListAsync(ct);
        if (offers.IsTruncated) throw new BillingException(BillingFailure.CatalogIncomplete);
        return offers.Plans.SingleOrDefault(p => p.Handle == handle)
            ?? throw new BillingException(BillingFailure.PlanNotOffered);
    }

    public static SubscriptionPlan? Project(Product p) =>
        !string.IsNullOrWhiteSpace(p.Handle) && !string.IsNullOrWhiteSpace(p.Name) &&
        p.PriceInCents is >= 0 && p.Interval is > 0 && p.IntervalUnit != null
            ? new(p.Handle, p.Name, p.PriceInCents.Value, p.Interval.Value, p.IntervalUnit.Value)
            : null;
}
