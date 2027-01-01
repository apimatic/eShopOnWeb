using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bounded stripes keep simultaneous clicks together without retaining user IDs.
    // Maxio's reference and uniqueness_token also cover retries from other instances.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        return (await LoadCatalogAsync(cancellationToken)).Plans;
    }

    private async Task<(List<SubscriptionPlan> Plans, string CollectionMethod)> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var site = (await client.GetAsync<SiteResponse>("site.json", cancellationToken)).Site
            ?? throw new MaxioException(MaxioError.InvalidResponse);
        var family = Uri.EscapeDataString(client.FamilyHandle);
        var plans = new List<SubscriptionPlan>();
        for (int page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}";
            var items = await client.GetAsync<ProductResponse[]>(path, cancellationToken);
            foreach (var item in items)
            {
                var product = item?.Product ?? throw new MaxioException(MaxioError.InvalidResponse);
                if (product.ProductFamily?.Handle == client.FamilyHandle && product.ArchivedAt == null
                    && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(product.ToPlan(site.Currency));
            }

            if (items.Length < pageSize)
                return (plans, site.RelationshipInvoicingEnabled ? "remittance" : "invoice");
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? [] : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(Subscriber subscriber, string productHandle, CancellationToken cancellationToken)
    {
        var gate = Gates[(uint)subscriber.UserId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var catalog = await LoadCatalogAsync(cancellationToken);
            if (!catalog.Plans.Any(plan => plan.Handle == productHandle))
                throw new MaxioException(MaxioError.PlanUnavailable);

            var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
            var existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
            if (existing != null)
                return new Enrollment(existing, false);

            var payload = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    payment_collection_method = catalog.CollectionMethod
                },
                uniqueness_token = Token($"subscribe:{customer.Reference}:{productHandle}")
            };
            try
            {
                var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", payload, cancellationToken);
                var subscription = MapSubscription(result, customer);
                if (subscription?.Plan.Handle != productHandle)
                    throw new MaxioException(MaxioError.InvalidResponse);

                return new Enrollment(subscription, true);
            }
            catch (MaxioException ex) when (ex.Error is MaxioError.Conflict or MaxioError.Rejected)
            {
                // A duplicate token alone doesn't prove that the original signup succeeded.
                var confirmed = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
                if (confirmed == null) throw;
                return new Enrollment(confirmed, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string Token(string operation) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operation)));

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await client.FindAsync<CustomerResponse>(path, cancellationToken);
        return result == null ? null : ValidateCustomer(result.Customer, reference);
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new MaxioException(MaxioError.InvalidResponse);

    private async Task<Customer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(subscriber.UserId);
        var existing = await FindCustomerAsync(reference, cancellationToken);
        if (existing != null) return existing;

        var payload = new
        {
            customer = new { reference, subscriber.Email, subscriber.FirstName, subscriber.LastName },
            uniqueness_token = Token($"customer:{reference}")
        };
        try
        {
            var result = await client.PostAsync<CustomerResponse>("customers.json", payload, cancellationToken);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (MaxioException ex) when (ex.Error is MaxioError.Conflict or MaxioError.Rejected)
        {
            var confirmed = await FindCustomerAsync(reference, cancellationToken);
            if (confirmed == null) throw;
            return confirmed;
        }
    }

    private async Task<Subscription?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken cancellationToken)
    {
        var subscriptions = await ReadSubscriptionsAsync(customer, cancellationToken);
        return subscriptions.FirstOrDefault(s => s.Plan.Handle == handle
            && s.State is not ("expired" or "canceled" or "failed_to_create"));
    }

    private async Task<IReadOnlyList<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken cancellationToken)
    {
        var results = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", cancellationToken);
        return results.Select(item => MapSubscription(item, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? MapSubscription(SubscriptionResponse? item, Customer customer)
    {
        var data = item?.Subscription;
        if (data?.Customer?.Id != customer.Id || data.Customer.Reference != customer.Reference
            || data.Id <= 0 || string.IsNullOrWhiteSpace(data.State))
            throw new MaxioException(MaxioError.InvalidResponse);

        // Component-only subscriptions have no product. A missing family on an
        // actual product must not be mistaken for absence during enrollment.
        if (data.Product == null) return null;
        if (string.IsNullOrWhiteSpace(data.Product.ProductFamily?.Handle))
            throw new MaxioException(MaxioError.InvalidResponse);
        if (data.Product.ProductFamily.Handle != client.FamilyHandle) return null;
        var plan = data.Product.ToPlan(data.Currency, data.ProductPriceInCents);
        return new Subscription(data.Id, plan, data.State, data.NextAssessmentAt);
    }

    private record SiteResponse(Site Site);
    private record Site(string Currency, [property: JsonRequired] bool RelationshipInvoicingEnabled);
    private record CustomerResponse(Customer Customer);
    private record Customer(long Id, string Reference);
    private record SubscriptionResponse(SubscriptionData Subscription);
    private record SubscriptionData(long Id, Customer Customer, Product? Product, long? ProductPriceInCents,
        string Currency, string State, DateTimeOffset? NextAssessmentAt);
    private record ProductResponse(Product Product);
    private record Family(string Handle);
    private record Product(string? Handle, string Name, [property: JsonRequired] long PriceInCents,
        int Interval, string IntervalUnit, Family ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
    {
        public SubscriptionPlan ToPlan(string? currency, long? subscribedPrice = null)
        {
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name)
                || string.IsNullOrWhiteSpace(currency) || Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
                throw new MaxioException(MaxioError.InvalidResponse);

            return new SubscriptionPlan(Handle, Name, subscribedPrice ?? PriceInCents, currency, Interval, IntervalUnit);
        }
    }
}
