using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling : ISubscriptionBilling
{
    // Bound local contention and avoid duplicate writes on double-click. Maxio's unique
    // references, not these process-local gates, enforce identity across hosts/restarts.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _client;
    private readonly string _family;

    public MaxioBilling(HttpClient http, IOptionsSnapshot<MaxioOptions> options, ILogger<MaxioBilling> logger)
    {
        options.Value.Configure(http);
        _family = options.Value.ProductFamilyHandle!;
        _client = new MaxioClient(http, logger);
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var (plans, _) = await CatalogAsync(cancellationToken);
        return plans;
    }

    private async Task<(List<SubscriptionPlan> Plans, Site Site)> CatalogAsync(CancellationToken ct)
    {
        const int pageSize = 100;
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        var site = (await _client.GetAsync<SiteResponse>("site.json", ct)).Site
            ?? throw new BillingException(BillingFailure.InvalidResponse);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var items = await _client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", ct);
            foreach (var item in items)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    plans.Add(product.ToPlan(site.Currency));
                }
            }
            if (items.Length < pageSize) return (plans, site);
        }
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (plans, site) = await CatalogAsync(cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle)) throw new BillingException(BillingFailure.UnknownPlan);
            // A card-optional product can still attempt an immediate automatic collection.
            var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

            var customerReference = CustomerReference(userId);
            // ApplicationUser has an email but no personal name fields. Maxio requires both names.
            var (result, _) = await _client.GetOrCreateAsync<CustomerResponse>("customers", customerReference, new
            {
                customer = new { firstName = "eShop", lastName = "Shopper", email, reference = customerReference }
            }, cancellationToken);
            var owner = VerifyCustomer(result, customerReference);

            // One enrollment per account and product handle, independent of catalog IDs or prices.
            var key = Encoding.UTF8.GetBytes($"{customerReference}:{productHandle}");
            var reference = "eshop-" + Convert.ToHexString(SHA256.HashData(key));
            var (response, created) = await _client.GetOrCreateAsync<SubscriptionResponse>("subscriptions", reference, new
            {
                subscription = new { customerId = owner.Id, productHandle, reference, paymentCollectionMethod }
            }, cancellationToken);
            var subscription = response.Subscription;
            if (subscription?.Reference != reference || subscription.Product?.Handle != productHandle ||
                subscription.Product.ProductFamily?.Handle != _family)
            {
                throw new BillingException(BillingFailure.InvalidResponse);
            }
            return new Enrollment(subscription.ToSubscription(owner), created);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var result = await _client.LookupAsync<CustomerResponse>("customers", reference, cancellationToken);
        if (result == null) return Array.Empty<ShopperSubscription>();

        var owner = VerifyCustomer(result, reference);
        var items = await _client.GetAsync<SubscriptionResponse[]>($"customers/{owner.Id}/subscriptions.json", cancellationToken);
        var subscriptions = new List<ShopperSubscription>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            if (subscription.Product?.ProductFamily?.Handle == _family)
            {
                subscriptions.Add(subscription.ToSubscription(owner));
            }
        }
        return subscriptions;
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static Customer VerifyCustomer(CustomerResponse result, string reference) =>
        result.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);
}
