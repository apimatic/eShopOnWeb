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

public class MaxioBilling : ISubscriptionBilling
{
    private readonly MaxioClient _client;
    // Bounded local gates coalesce double-clicks. Maxio's unique references are the cross-host guarantee.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioBilling(MaxioClient client) => _client = client;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await AvailableProductsAsync(cancellationToken);
        var site = await _client.GetAsync<SiteResponse>("site.json", cancellationToken);
        return products.Select(p => ToPlan(p, site.Site?.Currency, p.PriceInCents)).ToList();
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var products = await AvailableProductsAsync(cancellationToken);
        if (!products.Any(p => p.Handle == productHandle)) return null;

        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customerRef = CustomerReference(userId);
            // Identity stores email but has no given/family name. Maxio requires both fields.
            var (result, _) = await _client.GetOrCreateAsync<CustomerResponse>("customers", customerRef,
                new { Customer = new { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = customerRef } },
                cancellationToken);
            var customer = ValidateCustomer(result, customerRef);

            var reference = "eshop-sub-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{customerRef}:{productHandle}")));
            var (response, created) = await _client.GetOrCreateAsync<SubscriptionResponse>("subscriptions", reference,
                new
                {
                    Subscription = new
                    {
                        CustomerId = customer.Id,
                        ProductHandle = productHandle,
                        Reference = reference,
                        PaymentCollectionMethod = "remittance"
                    }
                }, cancellationToken);

            var subscription = response.Subscription;
            if (subscription?.Reference != reference || subscription.Product?.Handle != productHandle || !InFamily(subscription.Product))
                throw new BillingException(BillingFailure.Conflict);

            return new Enrollment(ToSubscription(subscription, customer), created);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var result = await _client.LookupAsync<CustomerResponse>("customers", reference, cancellationToken);
        if (result == null) return Array.Empty<Subscription>();

        var customer = ValidateCustomer(result, reference);
        var items = await _client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", cancellationToken);
        var subscriptions = new List<Subscription>();
        foreach (var item in items)
        {
            if (item?.Subscription?.Product == null) throw new BillingException(BillingFailure.InvalidResponse);
            if (InFamily(item.Subscription.Product)) subscriptions.Add(ToSubscription(item.Subscription, customer));
        }
        return subscriptions;
    }

    private async Task<List<Product>> AvailableProductsAsync(CancellationToken ct)
    {
        const int pageSize = 100;
        var path = $"product_families/handle:{Uri.EscapeDataString(_client.FamilyHandle)}/products.json";
        var products = new List<Product>();
        for (int page = 1; ; page++)
        {
            var items = await _client.GetAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", ct);
            foreach (var item in items)
            {
                var p = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (InFamily(p) && p.ProductFamily.ArchivedAt == null && p.ArchivedAt == null &&
                    !p.RequireCreditCard && !p.RequireShippingAddress && !p.RequireBillingAddress &&
                    !string.IsNullOrWhiteSpace(p.Handle) && p.PriceInCents >= 0 && p.Interval > 0)
                    products.Add(p);
            }
            if (items.Length < pageSize) return products;
        }
    }

    private bool InFamily(Product product) => product.ProductFamily?.Handle == _client.FamilyHandle;
    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static Customer ValidateCustomer(CustomerResponse response, string reference) =>
        response.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    private static Subscription ToSubscription(MaxioSubscription s, Customer customer)
    {
        if (s.Id <= 0 || s.Customer?.Id != customer.Id || s.Customer.Reference != customer.Reference || string.IsNullOrWhiteSpace(s.State))
            throw new BillingException(BillingFailure.InvalidResponse);

        // The subscribed version can have a different price from today's catalog.
        var plan = ToPlan(s.Product, s.Currency, s.ProductPriceInCents ?? s.Product.PriceInCents);
        return new Subscription(s.Id, plan, s.State, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan ToPlan(Product product, string? currency, long? price)
    {
        if (string.IsNullOrWhiteSpace(currency) || string.IsNullOrWhiteSpace(product.Name) ||
            string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.IntervalUnit) ||
            product.Interval <= 0 || price is null or < 0) throw new BillingException(BillingFailure.InvalidResponse);

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency, product.Interval, product.IntervalUnit);
    }
}
