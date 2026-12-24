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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioSubscriptionBilling(HttpClient http, IOptions<MaxioOptions> options) : ISubscriptionBilling
{
    private readonly MaxioClient _client = new(http);
    private readonly string _family = options.Value.ProductFamilyHandle;

    // Bound local contention without keeping a lock per account. Maxio references remain the
    // authoritative idempotency constraint across processes, restarts and lost responses.
    private static readonly SemaphoreSlim[] _signupLocks = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await _client.GetAsync<SiteResponse>("site.json", cancellationToken);
        if (string.IsNullOrWhiteSpace(site.Site?.Currency)) throw InvalidResponse();

        const int pageSize = 200;
        var plans = new Dictionary<string, SubscriptionPlan>();
        for (int page = 1; ; page++)
        {
            var products = await _client.GetAsync<ProductResponse[]>(
                $"products.json?page={page}&per_page={pageSize}", cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (Available(product)) plans[product.Handle] = ToPlan(product, site.Site.Currency);
            }
            if (products.Length < pageSize) return plans.Values.ToList();
        }
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var response = await _client.LookupAsync<ProductResponse>(
            $"products/handle/{Uri.EscapeDataString(productHandle)}.json", cancellationToken);
        if (response == null || response.Product?.Handle != productHandle || !Available(response.Product)) return null;

        var gate = _signupLocks[(uint)userId.GetHashCode() % _signupLocks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customerReference = CustomerReference(userId);
            var (result, _) = await _client.FindOrCreateAsync<CustomerResponse>("customers", customerReference,
                new
                {
                    // Identity has no first/last name fields. Do not infer personal names from the email.
                    customer = new { firstName = "eShop", lastName = "Shopper", email, reference = customerReference }
                }, cancellationToken);
            var customer = ValidateCustomer(result, customerReference);

            var reference = "eshop-" + Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{customerReference}:{_family}:{productHandle}")));
            var (enrollment, created) = await _client.FindOrCreateAsync<SubscriptionResponse>("subscriptions", reference,
                new
                {
                    subscription = new { customerId = customer.Id, productHandle, reference, paymentCollectionMethod = "remittance" }
                }, cancellationToken);
            var subscription = enrollment.Subscription;
            if (subscription?.Reference != reference || subscription.Product?.Handle != productHandle)
                throw InvalidResponse();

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
        var result = await _client.LookupAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        if (result == null) return Array.Empty<Subscription>();

        var customer = ValidateCustomer(result, reference);
        var items = await _client.GetAsync<SubscriptionResponse[]>(
            $"customers/{customer.Id}/subscriptions.json", cancellationToken);
        var subscriptions = new List<Subscription>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw InvalidResponse();
            if (subscription.Product?.ProductFamily?.Handle == _family)
                subscriptions.Add(ToSubscription(subscription, customer));
        }
        return subscriptions;
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static Customer ValidateCustomer(CustomerResponse result, string reference) =>
        result.Customer?.Reference == reference && result.Customer.Id > 0 ? result.Customer : throw InvalidResponse();

    private bool Available(Product product) => product.ProductFamily?.Handle == _family &&
        product.ArchivedAt == null && product.RequireCreditCard == false && !string.IsNullOrWhiteSpace(product.Handle);

    private Subscription ToSubscription(MaxioSubscription subscription, Customer customer)
    {
        if (subscription.Id <= 0 || subscription.Customer?.Id != customer.Id ||
            subscription.Customer.Reference != customer.Reference || subscription.Product?.ProductFamily?.Handle != _family ||
            string.IsNullOrWhiteSpace(subscription.State)) throw InvalidResponse();

        return new Subscription(subscription.Id, ToPlan(subscription.Product, subscription.Currency),
            subscription.State, subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan ToPlan(Product product, string currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            string.IsNullOrWhiteSpace(currency) || product.PriceInCents is null or < 0 ||
            product.Interval is null or <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit)) throw InvalidResponse();

        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value, currency,
            product.Interval.Value, product.IntervalUnit);
    }

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);
}
