using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bound the number of locks regardless of user count. Maxio references and
    // uniqueness tokens also protect requests reaching different API instances.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var products = await ListProductsAsync(cancellationToken);
        return products.Select(p => ToPlan(p, p.PriceInCents, site.Currency)).ToList();
    }

    private async Task<Site> GetSiteAsync(CancellationToken token)
    {
        var response = await client.GetAsync<SiteResponse>("site.json", token);
        if (response.Site == null || string.IsNullOrWhiteSpace(response.Site.Currency))
            throw new BillingException(BillingError.InvalidResponse);
        return response.Site;
    }

    private async Task<List<Product>> ListProductsAsync(CancellationToken token)
    {
        const int pageSize = 200;
        var products = new List<Product>();
        var family = Uri.EscapeDataString(client.Family);
        for (var page = 1; ; page++)
        {
            var results = await client.GetAsync<ProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}", token);
            foreach (var item in results)
            {
                var product = item?.Product ?? throw new BillingException(BillingError.InvalidResponse);
                if (product.ProductFamily?.Handle == client.Family && product.ArchivedAt == null &&
                    !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    products.Add(product);
            }

            if (results.Length < pageSize)
                return products;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await client.LookupAsync(reference, cancellationToken);
        if (customer == null)
            return Array.Empty<Subscription>();

        return await ReadSubscriptionsAsync(ValidateCustomer(customer, reference), cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string planHandle,
        CancellationToken cancellationToken)
    {
        var products = await ListProductsAsync(cancellationToken);
        var product = products.FirstOrDefault(p => p.Handle == planHandle);
        if (product == null)
            throw new BillingException(BillingError.UnknownPlan);

        var site = await GetSiteAsync(cancellationToken);
        var plan = ToPlan(product, product.PriceInCents, site.Currency);
        var reference = CustomerReference(userId);
        var gate = Gates[(uint)StringComparer.Ordinal.GetHashCode(reference) % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(reference, email, cancellationToken);
            var subscriptions = await ReadSubscriptionsAsync(customer, cancellationToken);
            var existing = CurrentSubscription(subscriptions, planHandle);
            if (existing != null)
                return new Enrollment(existing, false);

            var previousId = subscriptions.Where(s => s.Plan.Handle == plan.Handle)
                .Select(s => s.Id).DefaultIfEmpty().Max();
            return await EnrollAsync(customer, plan.Handle, previousId, site, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Enrollment> EnrollAsync(Customer customer, string handle, long previousId,
        Site site, CancellationToken token)
    {
        // A new enrollment after a terminal state gets a new reference.
        var key = Fingerprint($"subscription:{customer.Reference}:{handle}:{previousId}");
        var body = new
        {
            uniqueness_token = key,
            subscription = new
            {
                reference = key,
                customer_id = customer.Id,
                product_handle = handle,
                payment_collection_method = site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice"
            }
        };

        try
        {
            var result = await client.CreateAsync<SubscriptionResponse>("subscriptions.json", body, token);
            var created = ToSubscription(result.Subscription, customer);
            if (created.Plan.Handle != handle)
                throw new BillingException(BillingError.InvalidResponse);
            return new Enrollment(created, true);
        }
        catch (BillingException)
        {
            // A duplicate response only confirms receipt. Verify the actual result.
            var latest = await ReadSubscriptionsAsync(customer, token);
            var existing = CurrentSubscription(latest, handle);
            if (existing == null)
                throw;
            return new Enrollment(existing, false);
        }
    }

    private static Subscription? CurrentSubscription(IEnumerable<Subscription> subscriptions, string handle)
        => subscriptions.FirstOrDefault(s => s.Plan.Handle == handle &&
            s.State is not ("canceled" or "expired" or "failed_to_create"));

    private static string Fingerprint(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken token)
    {
        var found = await client.LookupAsync(reference, token);
        if (found != null)
            return ValidateCustomer(found, reference);

        var body = new
        {
            uniqueness_token = Fingerprint($"customer:{reference}:{email}"),
            // Identity stores no personal names. Maxio requires both fields.
            customer = new { reference, email, first_name = "eShop", last_name = "Shopper" }
        };
        try
        {
            var response = await client.CreateAsync<CustomerResponse>("customers.json", body, token);
            return ValidateCustomer(response, reference);
        }
        catch (BillingException)
        {
            found = await client.LookupAsync(reference, token);
            if (found == null)
                throw;
            return ValidateCustomer(found, reference);
        }
    }

    private static Customer ValidateCustomer(CustomerResponse response, string reference)
    {
        if (response.Customer is not { Id: > 0 } customer || customer.Reference != reference)
            throw new BillingException(BillingError.InvalidResponse);
        return customer;
    }

    private async Task<List<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken token)
    {
        var results = await client.GetAsync<SubscriptionResponse[]>(
            $"customers/{customer.Id}/subscriptions.json", token);
        var subscriptions = new List<Subscription>();
        foreach (var item in results)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingError.InvalidResponse);
            // A customer can also have productless subscriptions and other families.
            if (subscription.Product == null || subscription.Product.ProductFamily?.Handle != client.Family)
                continue;

            subscriptions.Add(ToSubscription(subscription, customer));
        }
        return subscriptions;
    }

    private Subscription ToSubscription(MaxioSubscription? data, Customer customer)
    {
        if (data == null || data.Id <= 0 || data.Customer?.Id != customer.Id ||
            data.Product?.ProductFamily?.Handle != client.Family || string.IsNullOrWhiteSpace(data.State))
            throw new BillingException(BillingError.InvalidResponse);

        var plan = ToPlan(data.Product, data.ProductPriceInCents ?? data.Product.PriceInCents, data.Currency);
        return new Subscription(data.Id, plan, data.State, data.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(Product product, long? price, string? currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price == null || string.IsNullOrWhiteSpace(currency) || product.Interval <= 0 ||
            string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingError.InvalidResponse);

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency,
            product.Interval, product.IntervalUnit);
    }
}
