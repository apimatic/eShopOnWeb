using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling(MaxioClient client, IOptions<MaxioOptions> options) : ISubscriptionBilling
{
    private readonly string _family = options.Value.ProductFamilyHandle;

    // Bound memory independently of the number of shoppers. Maxio's unique reference and
    // uniqueness_token also protect concurrent requests arriving on different API instances.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        return await ListPlansAsync(site.Currency, cancellationToken);
    }

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? [] : await ListSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var gate = Gates[(uint)reference.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var site = await GetSiteAsync(cancellationToken);
            var plans = await ListPlansAsync(site.Currency, cancellationToken);
            if (!plans.Any(p => p.ProductHandle == productHandle))
                throw new BillingException(BillingFailure.UnknownPlan);

            var customer = await client.FindCustomerAsync(reference, cancellationToken)
                ?? await client.CreateCustomerAsync(reference, email, cancellationToken);
            var subscriptions = await ListSubscriptionsAsync(customer, cancellationToken);
            var existing = Current(subscriptions, productHandle);
            if (existing != null) return new Enrollment(existing, false);

            // Use the same token after a lost response, but allow re-enrollment after termination.
            var previousId = subscriptions.Where(s => s.Plan.ProductHandle == productHandle)
                .Select(s => s.Id).DefaultIfEmpty().Max();
            var key = $"eshop:{customer.Id}:{productHandle}:{previousId}";
            var token = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            try
            {
                var created = await client.CreateSubscriptionAsync(customer.Id, productHandle, token,
                    site.RelationshipInvoicingEnabled, cancellationToken);
                if (created.Product?.Handle != productHandle || created.Product.ProductFamily?.Handle != _family)
                    throw new BillingException(BillingFailure.InvalidResponse);
                return new Enrollment(ToSubscription(created, customer), true);
            }
            catch (BillingException ex) when (ex.Failure is BillingFailure.Pending or BillingFailure.Unavailable)
            {
                // A 409 or transport failure does not prove that signup succeeded. Never blindly retry a write.
                existing = Current(await ListSubscriptionsAsync(customer, cancellationToken), productHandle);
                if (existing == null) throw;
                return new Enrollment(existing, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static Subscription? Current(IEnumerable<Subscription> subscriptions, string handle) =>
        subscriptions.FirstOrDefault(s => s.Plan.ProductHandle == handle &&
            s.State is not ("canceled" or "expired" or "failed_to_create"));

    private async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var site = (await client.GetAsync<SiteResponse>("site.json", ct)).Site;
        if (string.IsNullOrWhiteSpace(site?.Currency)) throw new BillingException(BillingFailure.InvalidResponse);
        return site;
    }

    private async Task<List<SubscriptionPlan>> ListPlansAsync(string currency, CancellationToken ct)
    {
        const int pageSize = 200;
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var rows = await client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", ct);
            foreach (var row in rows)
            {
                var product = row?.Product;
                if (product?.ProductFamily == null) throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily.Handle != _family || product.ProductFamily.ArchivedAt != null ||
                    product.ArchivedAt != null || product.RequireCreditCard || string.IsNullOrWhiteSpace(product.Handle))
                    continue;

                plans.Add(ToPlan(product, product.PriceInCents, currency));
            }
            if (rows.Length < pageSize) return plans;
        }
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var rows = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<Subscription>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription;
            if (subscription == null || subscription.Customer != customer)
                throw new BillingException(BillingFailure.InvalidResponse);
            // Component-only subscriptions explicitly return a null product. Missing fields
            // on a product must never look like permission to create another subscription.
            if (subscription.Product == null) continue;
            var family = subscription.Product.ProductFamily?.Handle;
            if (string.IsNullOrWhiteSpace(family)) throw new BillingException(BillingFailure.InvalidResponse);
            if (family == _family) subscriptions.Add(ToSubscription(subscription, customer));
        }
        return subscriptions;
    }

    private static Subscription ToSubscription(MaxioSubscription value, Customer customer)
    {
        if (value.Id <= 0 || value.Customer != customer || string.IsNullOrWhiteSpace(value.State) ||
            value.Product == null)
            throw new BillingException(BillingFailure.InvalidResponse);

        var plan = ToPlan(value.Product, value.ProductPriceInCents ?? value.Product.PriceInCents, value.Currency);
        return new Subscription(value.Id, plan, value.State, value.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(Product product, long? price, string currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price is null or < 0 || string.IsNullOrWhiteSpace(currency) ||
            product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingFailure.InvalidResponse);

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency, product.Interval, product.IntervalUnit);
    }
}
