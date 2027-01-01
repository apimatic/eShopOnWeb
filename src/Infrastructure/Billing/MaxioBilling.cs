using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling : ISubscriptionBilling
{
    private readonly MaxioClient _client;
    private readonly MaxioConcurrency _concurrency;
    private readonly string _family;

    public MaxioBilling(MaxioClient client, MaxioConcurrency concurrency, IOptions<MaxioOptions> options)
    {
        _client = client;
        _concurrency = concurrency;
        _family = options.Value.ProductFamilyHandle;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();
        await foreach (var product in ProductsAsync(cancellationToken))
            plans.Add(product.Plan(site.Currency));

        return plans;
    }

    public async Task<IReadOnlyList<ShopperSubscription>> GetSubscriptionsAsync(string userId,
        CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<ShopperSubscription>()
            : await ListAsync(customer, cancellationToken);
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var gate = _concurrency.ForShopper(userId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            await foreach (var product in ProductsAsync(cancellationToken))
            {
                if (product.Handle == productHandle)
                    return await EnrollAsync(CustomerReference(userId), email, product, cancellationToken);
            }
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Enrollment> EnrollAsync(string reference, string email, Product product, CancellationToken token)
    {
        var site = await GetSiteAsync(token);
        var customer = await FindCustomerAsync(reference, token) ?? await CreateCustomerAsync(reference, email, token);

        async Task<ShopperSubscription?> ExistingAsync() =>
            (await ListAsync(customer, token)).FirstOrDefault(s => s.Plan.ProductHandle == product.Handle);

        var existing = await ExistingAsync();
        if (existing != null)
            return new Enrollment(existing, false);

        // Stable across concurrent hosts and retries, including a lost POST response.
        var subscriptionReference = "eshop-" + Token($"subscription:{customer.Id}:{product.Handle}");
        var body = new
        {
            uniqueness_token = subscriptionReference,
            subscription = new
            {
                reference = subscriptionReference,
                customer_id = customer.Id,
                product_handle = product.Handle,
                payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
            }
        };

        try
        {
            var result = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", body, token);
            var created = ToSubscription(result.Subscription, customer);
            if (created?.Plan.ProductHandle != product.Handle)
                throw new BillingException(BillingError.InvalidResponse);
            return new Enrollment(created, true);
        }
        catch (BillingException ex) when (ShouldReconcile(ex))
        {
            existing = await ExistingAsync();
            if (existing == null) throw;
            return new Enrollment(existing, false);
        }
    }

    private async Task<Site> GetSiteAsync(CancellationToken token)
    {
        var site = (await _client.GetAsync<SiteResponse>("site.json", token)).Site;
        if (string.IsNullOrWhiteSpace(site?.Currency)) throw new BillingException(BillingError.InvalidResponse);
        return site;
    }

    private async IAsyncEnumerable<Product> ProductsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        const int pageSize = 200;
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        for (var page = 1; ; page++)
        {
            var rows = await _client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", token);
            foreach (var row in rows)
            {
                var product = row?.Product ?? throw new BillingException(BillingError.InvalidResponse);
                if (product.ProductFamily?.Handle == _family && product.ArchivedAt == null
                    && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    yield return product;
            }
            if (rows.Length < pageSize) yield break;
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await _client.LookupAsync<CustomerResponse>(path, token);
        return result == null ? null : VerifyCustomer(result.Customer, reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        var body = new
        {
            uniqueness_token = Token("customer:" + reference),
            // Identity stores no personal names. Maxio requires both fields.
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" }
        };
        try
        {
            var result = await _client.PostAsync<CustomerResponse>("customers.json", body, token);
            return VerifyCustomer(result.Customer, reference);
        }
        catch (BillingException ex) when (ShouldReconcile(ex))
        {
            var found = await FindCustomerAsync(reference, token);
            if (found == null) throw;
            return found;
        }
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer
            : throw new BillingException(BillingError.InvalidResponse);

    private async Task<IReadOnlyList<ShopperSubscription>> ListAsync(Customer customer, CancellationToken token)
    {
        var rows = await _client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", token);
        return rows.Select(row => ToSubscription(row?.Subscription, customer)).OfType<ShopperSubscription>().ToList();
    }

    private ShopperSubscription? ToSubscription(Subscription? subscription, Customer customer)
    {
        if (subscription?.Customer?.Id != customer.Id || subscription.Customer.Reference != customer.Reference)
            throw new BillingException(BillingError.InvalidResponse);

        var product = subscription.Product;
        if (product?.ProductFamily?.Handle != _family || string.IsNullOrWhiteSpace(product.Handle))
            return null;

        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State))
            throw new BillingException(BillingError.InvalidResponse);

        return new ShopperSubscription(subscription.Id,
            product.Plan(subscription.Currency, subscription.ProductPriceInCents),
            subscription.State, subscription.NextAssessmentAt);
    }

    private static bool ShouldReconcile(BillingException ex) => ex.Error is BillingError.Conflict
        or BillingError.Rejected or BillingError.Unavailable or BillingError.InvalidResponse;

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string Token(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private record SiteResponse(Site Site);
    private record Site(string Currency, bool RelationshipInvoicingEnabled);
    private record CustomerResponse(Customer Customer);
    private record Customer(long Id, string Reference);
    private record ProductResponse(Product Product);
    private record Family(string Handle);
    private record Product(string Handle, string Name, Family ProductFamily, long? PriceInCents,
        int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
    {
        public SubscriptionPlan Plan(string currency, long? subscribedPrice = null)
        {
            if ((subscribedPrice ?? PriceInCents) is not long price || Interval <= 0
                || string.IsNullOrWhiteSpace(IntervalUnit) || string.IsNullOrWhiteSpace(Name)
                || string.IsNullOrWhiteSpace(currency))
                throw new BillingException(BillingError.InvalidResponse);

            return new SubscriptionPlan(Handle, Name, price, currency, Interval, IntervalUnit);
        }
    }

    private record SubscriptionResponse(Subscription Subscription);
    private record Subscription(long Id, Customer Customer, Product? Product, string State,
        string Currency, long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt);
}
