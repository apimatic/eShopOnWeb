using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling(MaxioClient client, AppIdentityDbContext db) : ISubscriptionBilling
{
    private const int PageSize = 200;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await ReadSiteAsync(cancellationToken);
        return await ReadPlansAsync(site.Currency!, cancellationToken);
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer == null)
            return Array.Empty<Subscription>();

        return await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var site = await ReadSiteAsync(cancellationToken);
        var plans = await ReadPlansAsync(site.Currency!, cancellationToken);
        if (!plans.Any(p => p.ProductHandle == productHandle))
            return null;

        await using var lease = await EnrollmentLock.AcquireAsync(db, userId, cancellationToken);
        var reference = CustomerReference(userId);
        var customer = await FindCustomerAsync(reference, cancellationToken)
            ?? await CreateCustomerAsync(reference, email, cancellationToken);

        var existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
        if (existing != null)
            return new Enrollment(existing, false);

        var body = new
        {
            subscription = new
            {
                customer_id = customer.Id,
                product_handle = productHandle,
                reference = $"eshop-{customer.Id}-{productHandle}",
                payment_collection_method = site.RelationshipInvoicingEnabled == false ? "invoice" : "remittance"
            }
        };

        // Once dispatched, let the bounded HTTP write finish under the lock even if
        // the shopper disconnects and immediately resubmits.
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", body, CancellationToken.None);
            var subscription = MapSubscription(result.Subscription, customer);
            if (subscription?.Plan.ProductHandle != productHandle)
                throw InvalidResponse();

            return new Enrollment(subscription, true);
        }
        catch (MaxioException)
        {
            // The write may have committed even if its response was lost. Never retry a POST blindly.
            existing = await FindEnrollmentAsync(customer, productHandle, CancellationToken.None);
            if (existing != null)
                return new Enrollment(existing, false);
            throw;
        }
    }

    private async Task<Site> ReadSiteAsync(CancellationToken token)
    {
        var site = (await client.GetAsync<SiteResponse>("site.json", token)).Site;
        if (string.IsNullOrWhiteSpace(site?.Currency))
            throw InvalidResponse();
        return site;
    }

    private async Task<List<SubscriptionPlan>> ReadPlansAsync(string currency, CancellationToken token)
    {
        var plans = new List<SubscriptionPlan>();
        var family = Uri.EscapeDataString(client.Family);
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}";
            var products = await client.GetAsync<ProductResponse[]>(path, token);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle != client.Family || product.ProductFamily.ArchivedAt != null
                    || product.ArchivedAt != null || product.RequireCreditCard == true
                    || string.IsNullOrWhiteSpace(product.Handle))
                    continue;

                plans.Add(MapPlan(product, product.PriceInCents, currency));
            }
            if (products.Length < PageSize)
                return plans;
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var result = await client.LookupAsync(reference, token);
        return result == null ? null : CheckCustomer(result.Customer, reference);
    }

    private static Customer CheckCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        // ApplicationUser has no first or last name fields. Maxio requires both.
        var body = new { customer = new { reference, email, first_name = "eShop", last_name = "Shopper" } };
        try
        {
            var result = await client.PostAsync<CustomerResponse>("customers.json", body, token);
            return CheckCustomer(result.Customer, reference);
        }
        catch (MaxioException)
        {
            var existing = await FindCustomerAsync(reference, token);
            if (existing != null)
                return existing;
            throw;
        }
    }

    private async Task<Subscription?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken token) =>
        (await ReadSubscriptionsAsync(customer, token)).FirstOrDefault(s => s.Plan.ProductHandle == handle);

    private async Task<List<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken token)
    {
        var items = await client.GetAsync<SubscriptionResponse[]>(
            $"customers/{customer.Id}/subscriptions.json", token);
        var subscriptions = new List<Subscription>();
        foreach (var item in items)
        {
            var subscription = MapSubscription(item?.Subscription, customer);
            if (subscription != null)
                subscriptions.Add(subscription);
        }
        return subscriptions;
    }

    private Subscription? MapSubscription(BilledSubscription? item, Customer customer)
    {
        if (item == null || item.Id <= 0 || item.Customer != customer || string.IsNullOrWhiteSpace(item.State))
            throw InvalidResponse();

        // A customer can also have component-only subscriptions or belong to other product families.
        if (item.Product == null)
            return null;
        if (string.IsNullOrWhiteSpace(item.Product.ProductFamily?.Handle))
            throw InvalidResponse();
        if (item.Product.ProductFamily.Handle != client.Family)
            return null;

        var plan = MapPlan(item.Product, item.ProductPriceInCents ?? item.Product.PriceInCents, item.Currency);
        return new Subscription(item.Id, plan, item.State, item.NextAssessmentAt);
    }

    private static SubscriptionPlan MapPlan(Product product, long? price, string? currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
            || price == null || string.IsNullOrWhiteSpace(currency) || product.Interval is not > 0
            || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw InvalidResponse();

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency,
            product.Interval.Value, product.IntervalUnit);
    }

    private static MaxioException InvalidResponse() => new(BillingFailure.InvalidResponse);
}
