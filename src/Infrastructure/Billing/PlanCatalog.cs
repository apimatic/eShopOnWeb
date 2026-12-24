using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class PlanCatalog(MaxioAdvancedBillingClient client, MaxioSettings settings)
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListAsync(CancellationToken ct) => (await ReadAsync(ct)).Plans;

    private async Task<(IReadOnlyList<SubscriptionPlan> Plans, bool? RelationshipInvoicing)> ReadAsync(CancellationToken ct)
    {
        var site = (await client.Sites.ReadSite(cancellationToken: ct)).Site;
        if (site == null || settings.RequireSandbox && site.Test != true || string.IsNullOrWhiteSpace(site.Currency))
            throw new BillingException(BillingError.InvalidResponse);

        var plans = new Dictionary<string, SubscriptionPlan>(StringComparer.Ordinal);
        const int pageSize = 200;
        for (int page = 1; page <= 50; page++)
        {
            var products = await client.Products.ListProducts(new()
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException(BillingError.InvalidResponse);
                if (product.ProductFamily?.Handle != settings.ProductFamilyHandle || product.ProductFamily.ArchivedAt != null
                    || product.ArchivedAt != null || product.RequireCreditCard == true || product.RequireShippingAddress == true
                    || string.IsNullOrWhiteSpace(product.Handle)) continue;

                var plan = Project(product, product.PriceInCents, site.Currency);
                if (!plans.TryAdd(plan.Handle, plan)) throw new BillingException(BillingError.CatalogIncomplete);
            }
            if (products.Count < pageSize) return (plans.Values.ToList(), site.RelationshipInvoicingEnabled);
        }
        throw new BillingException(BillingError.CatalogIncomplete);
    }

    public async Task<(SubscriptionPlan Plan, CollectionMethod Collection)> RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var (plans, relationshipInvoicing) = await ReadAsync(ct);
        var plan = plans.SingleOrDefault(p => p.Handle == handle) ?? throw new BillingException(BillingError.PlanUnavailable);
        // Cardless signups must bill by invoice rather than attempt an immediate charge.
        return (plan, relationshipInvoicing switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            null => throw new BillingException(BillingError.InvalidResponse)
        });
    }

    public static SubscriptionPlan Project(Product product, long? price, string? currency)
    {
        if (string.IsNullOrWhiteSpace(product.Name) || string.IsNullOrWhiteSpace(product.Handle)
            || price is not >= 0 || string.IsNullOrWhiteSpace(currency) || product.Interval is not > 0
            || string.IsNullOrWhiteSpace(product.IntervalUnit?.Value))
            throw new BillingException(BillingError.InvalidResponse);
        return new(product.Handle, product.Name, price.Value, currency, product.Interval.Value, product.IntervalUnit.Value);
    }
}
