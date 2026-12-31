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

public sealed class MaxioBilling(MaxioClient client) : ISubscriptionBilling
{
    // Serialize double-clicks locally without retaining a lock per account. Maxio's
    // uniqueness_token protects the writes across replicas and ambiguous timeouts.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var products = await AvailableProductsAsync(ct);
        var site = await client.GetAsync<SiteResponse>("site.json", ct);
        return products.Select(p => p.ToPlan(site.Site?.Currency)).ToList();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), ct);
        return customer == null ? [] : await ReadSubscriptionsAsync(customer, ct);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct)
    {
        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            var products = await AvailableProductsAsync(ct);
            if (!products.Any(p => p.Handle == productHandle))
                throw new BillingException(BillingFailure.PlanUnavailable);

            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, ct);
            var previous = await FindEnrollmentAsync(customer, productHandle, ct);
            if (previous != null)
                return new Enrollment(previous, false);

            // An automatic collection would attempt to charge a card at signup.
            var reference = Token($"subscription:remittance:{customer.Id}:{productHandle}");
            var request = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    payment_collection_method = "remittance",
                    reference
                },
                uniqueness_token = reference
            };

            try
            {
                var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", request, ct);
                var subscription = ValidateOwner(result, customer);
                if (subscription.Product?.Handle != productHandle ||
                    subscription.Product.ProductFamily?.Handle != client.FamilyHandle)
                    throw InvalidResponse();

                return new Enrollment(subscription.ToSummary(), true);
            }
            catch (BillingException ex) when (ex.Failure is BillingFailure.Pending or BillingFailure.Rejected)
            {
                // A spent token does not prove the other request succeeded.
                var existing = await FindEnrollmentAsync(customer, productHandle, ct);
                if (existing == null) throw;
                return new Enrollment(existing, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<List<Product>> AvailableProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(client.FamilyHandle);
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}&include_archived=false";
            var items = await client.GetAsync<ProductResponse[]>(path, ct);
            foreach (var item in items)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle == client.FamilyHandle && product.ArchivedAt == null &&
                    !product.RequireCreditCard && product.HasRecurringPrice && !string.IsNullOrWhiteSpace(product.Handle))
                    products.Add(product);
            }
            if (items.Length < pageSize) return products;
        }
    }

    private static string Token(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    private static string CustomerReference(string userId) => "eshop-" + userId;

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await client.LookupAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
        return result == null ? null : ValidateCustomer(result, reference);
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing != null) return existing;

        // Identity stores no personal names. Use neutral labels for Maxio's required fields.
        var request = new
        {
            customer = new { first_name = "eShop", last_name = "Shopper", email, reference },
            uniqueness_token = Token($"customer:{reference}:{email}")
        };
        try
        {
            var result = await client.PostAsync<CustomerResponse>("customers.json", request, ct);
            return ValidateCustomer(result, reference);
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.Pending or BillingFailure.Rejected)
        {
            existing = await FindCustomerAsync(reference, ct);
            if (existing == null) throw;
            return existing;
        }
    }

    private static Customer ValidateCustomer(CustomerResponse result, string reference) =>
        result.Customer is { Id: > 0 } customer && customer.Reference == reference ? customer : throw InvalidResponse();

    private async Task<ShopperSubscription?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ReadSubscriptionsAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<List<ShopperSubscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var results = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        return results.Select(r => ValidateOwner(r, customer))
            .Where(s => s.Product?.ProductFamily?.Handle == client.FamilyHandle)
            .Select(s => s.ToSummary()).ToList();
    }

    private static Subscription ValidateOwner(SubscriptionResponse? result, Customer customer)
    {
        var subscription = result?.Subscription ?? throw InvalidResponse();
        if (subscription.Customer?.Id != customer.Id || subscription.Customer.Reference != customer.Reference)
            throw InvalidResponse();
        return subscription;
    }

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    private sealed record SiteResponse(Site? Site);
    private sealed record Site(string? Currency);
    private sealed record CustomerResponse(Customer? Customer);
    private sealed record Customer(long Id, string? Reference);
    private sealed record ProductResponse(Product? Product);
    private sealed record Family(string? Handle);
    private sealed record Product(string? Handle, string? Name, long? PriceInCents, int Interval,
        string? IntervalUnit, Family? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
    {
        public bool HasRecurringPrice => PriceInCents >= 0 && Interval > 0 && !string.IsNullOrWhiteSpace(IntervalUnit);

        public SubscriptionPlan ToPlan(string? currency, long? subscribedPrice = null)
        {
            var price = subscribedPrice ?? PriceInCents;
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price is null or < 0 ||
                string.IsNullOrWhiteSpace(currency) || Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
                throw InvalidResponse();

            return new SubscriptionPlan(Handle, Name, price.Value, currency, Interval, IntervalUnit);
        }
    }

    private sealed record SubscriptionResponse(Subscription? Subscription);
    private sealed record Subscription(long Id, string? State, Customer? Customer, Product? Product,
        long? ProductPriceInCents, string? Currency, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt)
    {
        public ShopperSubscription ToSummary()
        {
            if (Id <= 0 || string.IsNullOrWhiteSpace(State) || Product == null) throw InvalidResponse();
            return new ShopperSubscription(Id, Product.ToPlan(Currency, ProductPriceInCents), State,
                NextAssessmentAt ?? CurrentPeriodEndsAt);
        }
    }
}
