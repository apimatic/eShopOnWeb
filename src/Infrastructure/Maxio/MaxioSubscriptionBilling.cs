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

public sealed class MaxioSubscriptionBilling : ISubscriptionBilling
{
    // Bounded lock striping serializes double-clicks, including concurrent first purchases
    // of different plans. Maxio's uniqueness tokens also cover other app instances.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioClient _client;
    private readonly string _family;

    public MaxioSubscriptionBilling(MaxioClient client, IOptions<MaxioOptions> options)
    {
        _client = client;
        _family = options.Value.ProductFamilyHandle!;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        return await ListPlansAsync(site, cancellationToken);
    }

    private async Task<Site> GetSiteAsync(CancellationToken cancellationToken)
    {
        var result = await _client.GetAsync<SiteResponse>("site.json", cancellationToken);
        if (string.IsNullOrWhiteSpace(result.Site?.Currency))
            throw new BillingException(BillingError.InvalidResponse);
        return result.Site;
    }

    private async Task<List<SubscriptionPlan>> ListPlansAsync(Site site, CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json";
        for (var page = 1; ; page++)
        {
            var products = await _client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException(BillingError.InvalidResponse);
                if (product.ProductFamily?.Handle != _family || product.ProductFamily.ArchivedAt != null ||
                    product.ArchivedAt != null || string.IsNullOrWhiteSpace(product.Handle) ||
                    product.RequireCreditCard || product.RequireBillingAddress || product.RequireShippingAddress)
                    continue;

                plans.Add(ToPlan(product, product.PriceInCents, site.Currency));
            }
            if (products.Length < pageSize)
                return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer == null)
            return Array.Empty<Subscription>();

        return await ListSubscriptionsAsync(customer, cancellationToken);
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
            var plans = await ListPlansAsync(site, cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle))
                throw new BillingException(BillingError.UnknownPlan);

            var customer = await FindCustomerAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(reference, email, cancellationToken);

            var existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
            if (existing != null)
                return new Enrollment(existing, false);

            var token = Token($"subscription:{reference}:{productHandle}");
            var body = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    reference = token,
                    payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
                },
                uniqueness_token = token
            };

            try
            {
                var created = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
                var subscription = ToSubscription(created.Subscription, customer);
                if (subscription.Plan.Handle != productHandle)
                    throw new BillingException(BillingError.InvalidResponse);
                return new Enrollment(subscription, true);
            }
            catch (BillingException ex) when (ex.Error is BillingError.InProgress or BillingError.Rejected)
            {
                // A duplicate response does not prove that the first enrollment succeeded.
                var winner = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
                if (winner == null)
                    throw;
                return new Enrollment(winner, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(reference, cancellationToken);
        if (customer != null && (customer.Id <= 0 || customer.Reference != reference))
            throw new BillingException(BillingError.InvalidResponse);
        return customer;
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        var body = new
        {
            // Identity stores email but no first or last name. Maxio requires both.
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
            uniqueness_token = Token($"customer:{reference}")
        };

        try
        {
            var result = await _client.PostAsync<CustomerResponse>("customers.json", body, cancellationToken);
            if (result.Customer?.Reference != reference || result.Customer.Id <= 0)
                throw new BillingException(BillingError.InvalidResponse);
            return result.Customer;
        }
        catch (BillingException ex) when (ex.Error is BillingError.InProgress or BillingError.Rejected)
        {
            var winner = await FindCustomerAsync(reference, cancellationToken);
            if (winner == null)
                throw;
            return winner;
        }
    }

    private async Task<Subscription?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken cancellationToken)
    {
        var subscriptions = await ListSubscriptionsAsync(customer, cancellationToken);
        return subscriptions.FirstOrDefault(s => s.Plan.Handle == handle);
    }

    private async Task<List<Subscription>> ListSubscriptionsAsync(Customer customer, CancellationToken cancellationToken)
    {
        var path = $"customers/{customer.Id}/subscriptions.json";
        var results = await _client.GetAsync<SubscriptionResponse[]>(path, cancellationToken);
        var subscriptions = new List<Subscription>();
        foreach (var item in results)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingError.InvalidResponse);
            // Maxio also supports productless subscriptions. For a product, require
            // a known family before treating this as evidence the plan is absent.
            if (subscription.Product == null)
                continue;
            if (string.IsNullOrWhiteSpace(subscription.Product.ProductFamily?.Handle))
                throw new BillingException(BillingError.InvalidResponse);
            if (subscription.Product.ProductFamily.Handle == _family)
                subscriptions.Add(ToSubscription(subscription, customer));
        }
        return subscriptions;
    }

    private Subscription ToSubscription(MaxioSubscription subscription, Customer customer)
    {
        if (subscription?.Customer?.Id != customer.Id || subscription.Customer.Reference != customer.Reference ||
            subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) ||
            subscription.Product?.ProductFamily?.Handle != _family)
            throw new BillingException(BillingError.InvalidResponse);

        var product = subscription.Product;
        var plan = ToPlan(product, subscription.ProductPriceInCents ?? product.PriceInCents, subscription.Currency);
        return new Subscription(subscription.Id, plan, subscription.State,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan ToPlan(Product product, long? price, string currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price == null || string.IsNullOrWhiteSpace(currency) || product.Interval <= 0 ||
            string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingError.InvalidResponse);

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency, product.Interval, product.IntervalUnit);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string Token(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
