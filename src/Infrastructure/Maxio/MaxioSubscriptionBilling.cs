using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bound the number of locks even when many distinct users enroll. Maxio references
    // and uniqueness tokens protect against overlapping writes from other instances.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await GetProductsAsync(cancellationToken);
        var site = await client.GetAsync<SiteResponse>("site.json", cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Site?.Currency))
            throw new BillingException(BillingError.InvalidResponse);

        return products.Select(p => new SubscriptionPlan(p.Handle!, p.Name, p.PriceInCents!.Value,
            site.Site.Currency, p.Interval, p.IntervalUnit)).ToList();
    }

    private async Task<List<Product>> GetProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(client.FamilyHandle);
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var batch = await client.GetAsync<ProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}", ct);
            foreach (var item in batch)
            {
                var product = item?.Product;
                if (string.IsNullOrWhiteSpace(product?.ProductFamily?.Handle))
                    throw new BillingException(BillingError.InvalidResponse);

                if (product.ProductFamily.Handle != client.FamilyHandle || product.ArchivedAt != null
                    || product.RequireCreditCard || product.RequireShippingAddress || string.IsNullOrWhiteSpace(product.Handle))
                    continue;

                if (product.PriceInCents == null || product.Interval <= 0 ||
                    string.IsNullOrWhiteSpace(product.IntervalUnit) || string.IsNullOrWhiteSpace(product.Name))
                    throw new BillingException(BillingError.InvalidResponse);

                products.Add(product);
            }
            if (batch.Length < pageSize)
                return products;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await GetSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var gate = Gates[(uint)StringComparer.Ordinal.GetHashCode(userId) % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var products = await GetProductsAsync(cancellationToken);
            if (!products.Any(p => p.Handle == productHandle))
                throw new BillingException(BillingError.PlanUnavailable);

            var reference = CustomerReference(userId);
            var customer = await FindCustomerAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(reference, email, cancellationToken);
            var current = await GetSubscriptionsAsync(customer, cancellationToken);
            var existing = FindCurrent(current, productHandle);
            if (existing != null)
                return new Enrollment(existing, false);

            // A new enrollment after a terminal state is a distinct operation.
            var priorId = current.Where(s => s.ProductHandle == productHandle)
                .Max(s => (long?)s.SubscriptionId);
            var token = Token($"subscription:{customer.Id}:{productHandle}:{priorId}");
            var body = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    payment_collection_method = "remittance",
                    reference = token
                },
                uniqueness_token = token
            };
            try
            {
                var response = await client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
                var created = MapSubscription(response.Subscription, customer);
                if (created?.ProductHandle != productHandle)
                    throw new BillingException(BillingError.InvalidResponse);
                return new Enrollment(created, true);
            }
            catch (BillingException e) when (e.Error is BillingError.Conflict or BillingError.Rejected or BillingError.Timeout)
            {
                // A duplicate response doesn't establish that the earlier request succeeded.
                var refreshed = await GetSubscriptionsAsync(customer, cancellationToken);
                var winner = FindCurrent(refreshed, productHandle);
                if (winner == null) throw;
                return new Enrollment(winner, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static Subscription? FindCurrent(IEnumerable<Subscription> subscriptions, string handle)
        => subscriptions.FirstOrDefault(s => s.ProductHandle == handle
            && s.State is not ("canceled" or "expired" or "failed_to_create"));

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string Token(string operation)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operation)));

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await client.FindCustomerAsync(reference, ct);
        return result == null ? null : ValidateCustomer(result.Customer, reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // ApplicationUser has no personal name fields. Maxio requires both names.
        var body = new
        {
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
            uniqueness_token = Token($"customer:{reference}")
        };
        try
        {
            var response = await client.PostAsync<CustomerResponse>("customers.json", body, ct);
            return ValidateCustomer(response.Customer, reference);
        }
        catch (BillingException e) when (e.Error is BillingError.Conflict or BillingError.Rejected or BillingError.Timeout)
        {
            var winner = await FindCustomerAsync(reference, ct);
            if (winner == null) throw;
            return winner;
        }
    }

    private static Customer ValidateCustomer(Customer customer, string reference)
        => customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingError.InvalidResponse);

    private async Task<List<Subscription>> GetSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var items = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        return items.Select(item => MapSubscription(item?.Subscription, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? MapSubscription(MaxioSubscription? subscription, Customer customer)
    {
        if (subscription?.Customer?.Id != customer.Id || subscription.Customer.Reference != customer.Reference)
            throw new BillingException(BillingError.InvalidResponse);

        var product = subscription.Product;
        // Component-only subscriptions have no product. Never mistake missing family
        // information on an existing product for proof the shopper has no enrollment.
        if (product == null)
            return null;
        if (string.IsNullOrWhiteSpace(product.ProductFamily?.Handle))
            throw new BillingException(BillingError.InvalidResponse);
        if (product.ProductFamily.Handle != client.FamilyHandle)
            return null;

        var price = subscription.ProductPriceInCents ?? product.PriceInCents;
        if (price == null || subscription.Id <= 0 || string.IsNullOrWhiteSpace(product.Handle)
            || string.IsNullOrWhiteSpace(product.Name) || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit)
            || string.IsNullOrWhiteSpace(subscription.Currency) || string.IsNullOrWhiteSpace(subscription.State))
            throw new BillingException(BillingError.InvalidResponse);

        return new Subscription(subscription.Id, product.Handle, product.Name, price.Value, subscription.Currency,
            product.Interval, product.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }
}
