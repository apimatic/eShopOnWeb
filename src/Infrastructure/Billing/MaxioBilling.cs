using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling : ISubscriptionBilling
{
    private readonly MaxioClient _client;
    private readonly string _family;

    public MaxioBilling(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioBilling> logger)
    {
        _client = new MaxioClient(http, options.Value, logger);
        _family = options.Value.ProductFamilyHandle;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();
        const int pageSize = 200;
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(_family)}/products.json?page={page}&per_page={pageSize}";
            var products = await _client.GetAsync<ProductResponse[]>(path, cancellationToken);
            foreach (var response in products)
            {
                var product = response?.Product ?? throw new BillingException();
                if (IsAvailable(product)) plans.Add(ToPlan(product, site.Currency));
            }
            if (products.Length < pageSize) return plans;
        }
    }

    public async Task<Enrollment?> SubscribeAsync(BillingCustomer customer, string productHandle, CancellationToken cancellationToken)
    {
        // Revalidate against the live catalog, including the configured family, before any writes.
        var match = await _client.FindAsync<ProductResponse>($"products/handle/{Uri.EscapeDataString(productHandle)}.json", cancellationToken);
        if (match == null) return null;
        var product = match.Product ?? throw new BillingException();
        if (product.Handle != productHandle || !IsAvailable(product)) return null;
        var site = await GetSiteAsync(cancellationToken);
        var customerRef = CustomerReference(customer.UserId);
        var (result, _) = await _client.GetOrCreateAsync<CustomerResponse>("customers", customerRef,
            new { customer = new { customer.FirstName, customer.LastName, customer.Email, Reference = customerRef } }, cancellationToken);
        var owner = ValidateCustomer(result, customerRef);

        // One enrollment per account and plan. Use stable handles, never a seeded numeric ID.
        var key = Encoding.UTF8.GetBytes($"{customerRef}:{productHandle}");
        var reference = "eshop-" + Convert.ToHexString(SHA256.HashData(key));
        var (response, created) = await _client.GetOrCreateAsync<SubscriptionResponse>("subscriptions", reference,
            new
            {
                subscription = new
                {
                    ProductHandle = productHandle,
                    CustomerId = owner.Id,
                    Reference = reference,
                    PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice"
                }
            }, cancellationToken);
        // A racing lookup can see Maxio's provisional record before the initial invoice settles.
        // Refresh only reads, briefly; if still pending, report that state rather than invent a date.
        var subscription = ValidateOwner(response, owner);
        for (var attempt = 0; subscription.State == "pending" && attempt < 3; attempt++)
        {
            await Task.Delay(250 << attempt, cancellationToken);
            var refreshed = await _client.LookupAsync<SubscriptionResponse>("subscriptions", reference, cancellationToken);
            subscription = ValidateOwner(refreshed, owner);
        }
        if (subscription.Reference != reference || subscription.Product?.Handle != productHandle ||
            subscription.Product.ProductFamily?.Handle != _family) throw new BillingException();
        return new Enrollment(ToSubscription(subscription), created);
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var result = await _client.LookupAsync<CustomerResponse>("customers", reference, cancellationToken);
        if (result == null) return Array.Empty<Subscription>();

        var owner = ValidateCustomer(result, reference);
        var subscriptions = await _client.GetAsync<SubscriptionResponse[]>($"customers/{owner.Id}/subscriptions.json", cancellationToken);
        return subscriptions.Select(s => ValidateOwner(s, owner))
            .Where(s => s.Product?.ProductFamily?.Handle == _family)
            .Select(ToSubscription).ToArray();
    }

    private async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var response = await _client.GetAsync<SiteResponse>("site.json", ct);
        if (response.Site?.RelationshipInvoicingEnabled == null || string.IsNullOrWhiteSpace(response.Site.Currency))
            throw new BillingException();
        return response.Site;
    }

    private bool IsAvailable(Product product) => product.ProductFamily?.Handle == _family &&
        product.ProductFamily.ArchivedAt == null && product.ArchivedAt == null && !string.IsNullOrWhiteSpace(product.Handle) &&
        product.RequireCreditCard == false && product.PriceInCents >= 0 && product.Interval > 0;

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static Customer ValidateCustomer(CustomerResponse result, string reference) =>
        result.Customer is { Id: > 0 } customer && customer.Reference == reference ? customer : throw new BillingException();

    private static Signup ValidateOwner(SubscriptionResponse? response, Customer owner) =>
        response?.Subscription is { Id: > 0 } signup && signup.Customer == owner ? signup : throw new BillingException();

    private static SubscriptionPlan ToPlan(Product product, string? currency)
    {
        if (string.IsNullOrWhiteSpace(product.Name) || string.IsNullOrWhiteSpace(product.Handle) ||
            string.IsNullOrWhiteSpace(currency) || string.IsNullOrWhiteSpace(product.IntervalUnit) ||
            product.Interval <= 0 || product.PriceInCents is null or < 0) throw new BillingException();
        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value, currency,
            product.Interval, product.IntervalUnit);
    }

    private static Subscription ToSubscription(Signup signup)
    {
        if (string.IsNullOrWhiteSpace(signup.State) || signup.Product == null) throw new BillingException();
        return new Subscription(signup.Id, ToPlan(signup.Product, signup.Currency), signup.State,
            signup.NextAssessmentAt ?? signup.CurrentPeriodEndsAt);
    }

    private record SiteResponse(Site? Site);
    private record Site(string Currency, bool? RelationshipInvoicingEnabled);
    private record ProductResponse(Product? Product);
    private record Family(string Handle, DateTimeOffset? ArchivedAt);
    private record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
        bool? RequireCreditCard, DateTimeOffset? ArchivedAt, Family? ProductFamily);
    private record CustomerResponse(Customer? Customer);
    private record Customer(long Id, string Reference);
    private record SubscriptionResponse(Signup? Subscription);
    private record Signup(long Id, string Reference, string State, string Currency, Customer? Customer,
        Product? Product, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
}
