using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling : ISubscriptionBilling
{
    private readonly MaxioClient _client;

    // Bound memory even for a large user base. These gates only reduce concurrent
    // writes within one process; Maxio's unique references enforce idempotency.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1)).ToArray();

    public MaxioBilling(MaxioClient client) => _client = client;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await _client.GetAsync<SiteResponse>("site.json", cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Site?.Currency)) throw InvalidResponse();

        var plans = new List<SubscriptionPlan>();
        await foreach (var product in AvailableProductsAsync(cancellationToken))
        {
            plans.Add(product.ToPlan(product.PriceInCents, site.Site.Currency));
        }
        return plans;
    }

    private async IAsyncEnumerable<Product> AvailableProductsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(_client.FamilyHandle);
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}&include_archived=false";
            var products = await _client.GetAsync<ProductResponse[]>(path, token);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle == _client.FamilyHandle && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !string.IsNullOrWhiteSpace(product.Handle) &&
                    !product.RequireCreditCard && !product.RequireShippingAddress)
                {
                    yield return product;
                }
            }
            if (products.Length < pageSize) yield break;
        }
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var gate = Gates[(byte)StringComparer.Ordinal.GetHashCode(userId)];
        await gate.WaitAsync(cancellationToken);
        try
        {
            await foreach (var product in AvailableProductsAsync(cancellationToken))
            {
                if (product.Handle == productHandle)
                {
                    return await EnrollAsync(userId, email, productHandle, cancellationToken);
                }
            }
            throw new BillingException(BillingFailure.UnknownPlan);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Enrollment> EnrollAsync(string userId, string email, string productHandle, CancellationToken token)
    {
        var customerReference = CustomerReference(userId);
        var customer = await FindCustomerAsync(customerReference, token);
        if (customer == null)
        {
            // ApplicationUser has no given/family name. Use a neutral display label,
            // never an untrusted customer ID or email supplied by the caller.
            var body = new { customer = new { first_name = "eShop", last_name = "Shopper", email, reference = customerReference } };
            var created = await _client.CreateAsync<CustomerResponse>("customers.json", body, token);
            customer = created == null ? await FindCustomerAsync(customerReference, token) : ValidateCustomer(created, customerReference);
            if (customer == null) throw new BillingException(BillingFailure.Rejected);
        }

        // One enrollment per identity and product, independent of catalog numeric IDs.
        var reference = "eshop-sub-" + Digest(customerReference + ":" + productHandle);
        var path = $"subscriptions/lookup.json?reference={reference}";
        var result = await _client.LookupAsync<SubscriptionResponse>(path, token);
        var isNew = false;
        if (result == null)
        {
            // A card-optional product can still default to automatic collection.
            // Use invoice billing explicitly for this cardless flow.
            var site = await _client.GetAsync<SiteResponse>("site.json", token);
            var collectionMethod = site.Site?.RelationshipInvoicingEnabled switch
            {
                true => "remittance",
                false => "invoice",
                null => throw InvalidResponse()
            };
            var body = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    payment_collection_method = collectionMethod,
                    reference
                }
            };
            result = await _client.CreateAsync<SubscriptionResponse>("subscriptions.json", body, token);
            isNew = result != null;
            result ??= await _client.LookupAsync<SubscriptionResponse>(path, token)
                ?? throw new BillingException(BillingFailure.Rejected);
        }

        var subscription = result.Subscription;
        if (subscription?.Reference != reference || subscription.Product?.Handle != productHandle ||
            subscription.Product.ProductFamily?.Handle != _client.FamilyHandle) throw InvalidResponse();
        return new Enrollment(subscription.ToSubscription(customer), isNew);
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer == null) return Array.Empty<Subscription>();

        var rows = await _client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", cancellationToken);
        var subscriptions = new List<Subscription>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription ?? throw InvalidResponse();
            if (subscription.Product?.ProductFamily?.Handle == _client.FamilyHandle)
            {
                subscriptions.Add(subscription.ToSubscription(customer));
            }
        }
        return subscriptions;
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var response = await _client.LookupAsync<CustomerResponse>($"customers/lookup.json?reference={reference}", token);
        return response == null ? null : ValidateCustomer(response, reference);
    }

    private static Customer ValidateCustomer(CustomerResponse response, string reference) =>
        response.Customer is { Id: > 0 } customer && customer.Reference == reference ? customer : throw InvalidResponse();

    private static string CustomerReference(string userId) => "eshop-user-" + Digest(userId);
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    private record SiteResponse(Site? Site);
    private record Site(string? Currency, bool? RelationshipInvoicingEnabled);
    private record CustomerResponse(Customer? Customer);
    private record Customer(long Id, string? Reference);
    private record ProductResponse(Product? Product);
    private record Family(string? Handle, DateTimeOffset? ArchivedAt);
    private record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
        Family? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard, bool RequireShippingAddress)
    {
        public SubscriptionPlan ToPlan(long? price, string? currency)
        {
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price == null ||
                string.IsNullOrWhiteSpace(currency) || Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit)) throw InvalidResponse();
            return new SubscriptionPlan(Handle, Name, price.Value, currency, Interval, IntervalUnit);
        }
    }

    private record SubscriptionResponse(BilledSubscription? Subscription);
    private record BilledSubscription(long Id, string? Reference, Customer? Customer, Product? Product, string? State,
        long? ProductPriceInCents, string? Currency, DateTimeOffset? NextAssessmentAt)
    {
        public Subscription ToSubscription(Customer owner)
        {
            if (Customer != owner || Id <= 0 || Product == null || string.IsNullOrWhiteSpace(State)) throw InvalidResponse();
            // The subscribed price can differ from today's published product price.
            return new Subscription(Id, Product.ToPlan(ProductPriceInCents, Currency), State, NextAssessmentAt);
        }
    }
}
