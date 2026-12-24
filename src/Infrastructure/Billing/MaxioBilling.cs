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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling(MaxioClient client, MaxioLimits limits, IOptions<MaxioOptions> options) : ISubscriptionBilling
{
    private readonly string _family = options.Value.ProductFamilyHandle;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var site = await ReadSiteAsync(ct);
        var plans = new List<SubscriptionPlan>();
        const int pageSize = 200;
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json?page={page}&per_page={pageSize}";
            var products = await client.GetAsync<ProductResponse[]>(path, ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (Available(product)) plans.Add(ToPlan(product, site.Currency));
            }
            if (products.Length < pageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListAsync(string userId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(userId, ct);
        return customer == null ? Array.Empty<ShopperSubscription>() : await ReadSubscriptionsAsync(customer, ct);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct)
    {
        var gate = limits.ForShopper(userId);
        await gate.WaitAsync(ct);
        try
        {
            var product = await client.LookupAsync<ProductResponse>($"products/handle/{Uri.EscapeDataString(productHandle)}.json", ct);
            if (product?.Product == null || product.Product.Handle != productHandle || !Available(product.Product))
                throw new BillingException(BillingFailure.UnknownPlan);

            var site = await ReadSiteAsync(ct);
            if (!site.Test) throw new BillingException(BillingFailure.Unavailable);

            var plan = ToPlan(product.Product, site.Currency);
            var customer = await FindCustomerAsync(userId, ct) ?? await CreateCustomerAsync(userId, email, ct);
            var existing = await FindEnrollmentAsync(customer, plan.Handle, ct);
            if (existing != null) return new Enrollment(existing, false);

            return await CreateEnrollmentAsync(customer, plan.Handle, site, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Enrollment> CreateEnrollmentAsync(Customer customer, string handle, Site site, CancellationToken ct)
    {
        // The same operation on another instance (or after a lost response) sends the same token.
        var reference = Token($"subscription:{customer.Reference}:{handle}");
        SubscriptionResponse result;
        try
        {
            result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", new
            {
                subscription = new
                {
                    product_handle = handle,
                    customer_id = customer.Id,
                    reference,
                    payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
                },
                uniqueness_token = reference
            }, ct);
        }
        catch (BillingException)
        {
            // A conflict or timeout isn't proof that a signup succeeded. Never blindly repeat a POST.
            var recovered = await FindEnrollmentAsync(customer, handle, ct);
            if (recovered != null) return new Enrollment(recovered, false);
            throw;
        }

        if (result.Subscription is not { Id: > 0 } created) throw InvalidResponse();
        var read = await client.GetAsync<SubscriptionResponse>($"subscriptions/{created.Id}.json", ct);
        var confirmed = ToSubscription(read.Subscription, customer);
        if (confirmed?.Id != created.Id || confirmed.Plan.Handle != handle) throw InvalidResponse();
        return new Enrollment(confirmed, true);
    }

    private async Task<Site> ReadSiteAsync(CancellationToken ct)
    {
        var site = (await client.GetAsync<SiteResponse>("site.json", ct)).Site;
        if (string.IsNullOrWhiteSpace(site?.Currency)) throw InvalidResponse();
        return site;
    }

    private bool Available(Product product) => product.ProductFamily?.Handle == _family &&
        product.ProductFamily.ArchivedAt == null && product.ArchivedAt == null && !product.RequireCreditCard &&
        !string.IsNullOrWhiteSpace(product.Handle);

    private async Task<Customer?> FindCustomerAsync(string userId, CancellationToken ct)
    {
        var response = await client.LookupAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(userId)}", ct);
        return response == null ? null : ValidateCustomer(response.Customer, userId);
    }

    private async Task<Customer> CreateCustomerAsync(string userId, string email, CancellationToken ct)
    {
        try
        {
            // Identity has no first/last name fields. Use a neutral account label instead of parsing email as a name.
            var response = await client.PostAsync<CustomerResponse>("customers.json", new
            {
                customer = new { reference = userId, email, first_name = "eShop", last_name = "Shopper" },
                uniqueness_token = Token($"customer:{userId}")
            }, ct);
            return ValidateCustomer(response.Customer, userId);
        }
        catch (BillingException)
        {
            var recovered = await FindCustomerAsync(userId, ct);
            if (recovered != null) return recovered;
            throw;
        }
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    private async Task<ShopperSubscription?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ReadSubscriptionsAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle &&
            s.State is not ("canceled" or "expired" or "failed_to_create"));

    private async Task<List<ShopperSubscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var responses = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<ShopperSubscription>();
        foreach (var response in responses)
        {
            var subscription = ToSubscription(response?.Subscription, customer);
            if (subscription != null) subscriptions.Add(subscription);
        }
        return subscriptions;
    }

    private ShopperSubscription? ToSubscription(Subscription? value, Customer customer)
    {
        if (value?.Customer?.Id != customer.Id || value.Customer.Reference != customer.Reference) throw InvalidResponse();
        if (value.Product == null) return null; // Productless subscriptions are not eShop plans.
        if (string.IsNullOrWhiteSpace(value.Product.ProductFamily?.Handle)) throw InvalidResponse();
        if (value.Product.ProductFamily.Handle != _family) return null;
        if (value.Id <= 0 || string.IsNullOrWhiteSpace(value.State)) throw InvalidResponse();
        var plan = ToPlan(value.Product, value.Currency, value.ProductPriceInCents);
        return new ShopperSubscription(value.Id, plan, value.State, value.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(Product product, string currency, long? subscribedPrice = null)
    {
        var price = subscribedPrice ?? product.PriceInCents;
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            string.IsNullOrWhiteSpace(product.IntervalUnit) || product.Interval <= 0 || price == null ||
            string.IsNullOrWhiteSpace(currency)) throw InvalidResponse();
        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency, product.Interval, product.IntervalUnit);
    }

    private static string Token(string operation) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(operation)).AsSpan(0, 16)).ToString();
    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    private record SiteResponse(Site Site);
    private record Site(string Currency, bool Test, bool RelationshipInvoicingEnabled);
    private record ProductResponse(Product Product);
    private record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
        Family ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);
    private record Family(string Handle, DateTimeOffset? ArchivedAt);
    private record CustomerResponse(Customer Customer);
    private record Customer(long Id, string Reference);
    private record SubscriptionResponse(Subscription Subscription);
    private record Subscription(long Id, string State, Customer Customer, Product? Product, long? ProductPriceInCents,
        string Currency, DateTimeOffset? NextAssessmentAt);
}
