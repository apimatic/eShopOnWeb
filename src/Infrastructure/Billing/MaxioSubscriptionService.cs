using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioSubscriptionService : ISubscriptionService
{
    // Bounded, process-local coordination avoids racing the read/create sequence on double-clicks.
    // Maxio references and uniqueness tokens protect retries across processes.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _client;

    public MaxioSubscriptionService(MaxioClient client)
    {
        _client = client;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await GetProductsAsync(cancellationToken);
        var site = await _client.SendAsync<SiteResponse>("site.json", cancellationToken);
        return products.Select(p => p.ToPlan(site.Site?.Currency)).ToList();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<ShopperSubscription>() : await ListAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var gate = Gates[(uint)reference.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var products = await GetProductsAsync(cancellationToken);
            if (!products.Any(p => p.Handle == productHandle))
                throw new BillingException(BillingFailure.InvalidPlan);

            var customer = await FindCustomerAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(reference, email, cancellationToken);

            var subscriptions = await ListAsync(customer, cancellationToken);
            var existing = Current(subscriptions, productHandle);
            if (existing != null)
                return new Enrollment(existing, false);

            // A new enrollment after cancellation must have a different token from its predecessor.
            var previousId = subscriptions.Where(s => s.Plan.ProductHandle == productHandle)
                .Select(s => s.Id).DefaultIfEmpty().Max();
            var token = Token($"subscribe:{customer.Id}:{previousId}:{productHandle}");
            var request = new
            {
                Subscription = new
                {
                    CustomerId = customer.Id,
                    ProductHandle = productHandle,
                    PaymentCollectionMethod = "remittance",
                    Reference = token
                },
                UniquenessToken = token
            };

            try
            {
                var result = await _client.SendAsync<SubscriptionResponse>("subscriptions.json", cancellationToken, request);
                var created = ToSubscription(result.Subscription, customer);
                if (created == null || created.Plan.ProductHandle != productHandle)
                    throw new BillingException(BillingFailure.InvalidResponse);

                return new Enrollment(created, true);
            }
            catch (MaxioRequestException ex) when (ex.Status is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
            {
                // A duplicate response alone does not establish that the first signup succeeded.
                existing = Current(await ListAsync(customer, cancellationToken), productHandle);
                if (existing == null) throw;
                return new Enrollment(existing, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<List<Product>> GetProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(_client.FamilyHandle);
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}";
            var results = await _client.SendAsync<ProductResponse[]>(path, ct);
            foreach (var row in results)
            {
                var product = row?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle == _client.FamilyHandle && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    products.Add(product);
            }

            if (results.Length < pageSize) return products;
        }
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
            var result = await _client.SendAsync<CustomerResponse>(path, ct);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (MaxioRequestException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity stores email but has no first/last name fields. Both are required on signup.
        var request = new
        {
            Customer = new { Reference = reference, Email = email, FirstName = "eShop", LastName = "Shopper" },
            UniquenessToken = Token($"customer:{reference}")
        };

        try
        {
            var result = await _client.SendAsync<CustomerResponse>("customers.json", ct, request);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (MaxioRequestException ex) when (ex.Status is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            var customer = await FindCustomerAsync(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    private async Task<List<ShopperSubscription>> ListAsync(Customer customer, CancellationToken ct)
    {
        var rows = await _client.SendAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        return rows.Select(row => ToSubscription(row?.Subscription, customer)).OfType<ShopperSubscription>().ToList();
    }

    private ShopperSubscription? ToSubscription(Subscription? item, Customer owner)
    {
        if (item?.Id is not > 0 || item.Customer?.Id != owner.Id || item.Customer.Reference != owner.Reference ||
            string.IsNullOrWhiteSpace(item.State))
            throw new BillingException(BillingFailure.InvalidResponse);

        // Productless subscriptions are valid in Maxio. A partial product must not
        // hide an existing enrollment and allow a second write.
        if (item.Product == null)
            return null;
        if (string.IsNullOrWhiteSpace(item.Product.ProductFamily?.Handle))
            throw new BillingException(BillingFailure.InvalidResponse);
        if (item.Product.ProductFamily.Handle != _client.FamilyHandle)
            return null;

        var plan = item.Product.ToPlan(item.Currency, item.ProductPriceInCents);
        return new ShopperSubscription(item.Id, plan, item.State, item.NextAssessmentAt);
    }

    private static ShopperSubscription? Current(IEnumerable<ShopperSubscription> items, string handle) =>
        items.FirstOrDefault(s => s.Plan.ProductHandle == handle && s.State is not ("canceled" or "expired" or "failed_to_create"));

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string Token(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private record SiteResponse(Site? Site);
    private record Site(string? Currency);
    private record CustomerResponse(Customer? Customer);
    private record Customer(long Id, string? Reference);
    private record SubscriptionResponse(Subscription? Subscription);
    private record Subscription(long Id, Customer? Customer, Product? Product, string? State,
        long? ProductPriceInCents, string? Currency, DateTimeOffset? NextAssessmentAt);
    private record ProductResponse(Product? Product);
    private record ProductFamily(string? Handle, DateTimeOffset? ArchivedAt);
    private record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
        ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
    {
        public SubscriptionPlan ToPlan(string? currency, long? subscriptionPrice = null)
        {
            var price = subscriptionPrice ?? PriceInCents;
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || price == null ||
                Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit) || string.IsNullOrWhiteSpace(currency))
                throw new BillingException(BillingFailure.InvalidResponse);

            return new SubscriptionPlan(Handle, Name, price.Value, currency, Interval, IntervalUnit);
        }
    }
}
