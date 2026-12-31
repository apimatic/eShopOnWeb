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

public sealed class MaxioBilling : ISubscriptionBilling
{
    // Bound memory while serializing double clicks in this process. Maxio's unique
    // customer reference and submission tokens also protect concurrent API hosts.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioClient _client;

    public MaxioBilling(MaxioClient client) => _client = client;

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        return await LoadPlansAsync(site.Currency, cancellationToken);
    }

    private async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var response = await _client.GetAsync<SiteResponse>("site.json", ct);
        return response.Site ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    private async Task<List<SubscriptionPlan>> LoadPlansAsync(string currency, CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var family = Uri.EscapeDataString(_client.Family);
        for (var page = 1; ; page++)
        {
            var items = await _client.GetAsync<ProductResponse[]>(
                $"product_families/handle:{family}/products.json?include_archived=false&page={page}&per_page={pageSize}", ct);

            foreach (var item in items)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle == _client.Family && product.ArchivedAt == null &&
                    product.RequireCreditCard == false && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(product.ToPlan(currency, product.PriceInCents));
            }

            if (items.Length < pageSize)
                return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var result = await _client.LookupAsync(reference, cancellationToken);
        if (result == null)
            return Array.Empty<Subscription>();

        var customer = CheckCustomer(result, reference);
        var subscriptions = await ListAsync(customer, cancellationToken);
        return subscriptions.Select(item => item.Subscription.ToSubscription(customer)).ToList();
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var site = await GetSiteAsync(cancellationToken);
            var plans = await LoadPlansAsync(site.Currency, cancellationToken);
            if (!plans.Any(plan => plan.Handle == productHandle))
                throw new BillingException(BillingFailure.PlanNotFound);

            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);

            async Task<SubscriptionResponse?> FindExistingAsync() =>
                (await ListAsync(customer, cancellationToken)).FirstOrDefault(
                    item => item.Subscription.Product?.Handle == productHandle);

            var existing = await FindExistingAsync();
            if (existing != null)
                return new Enrollment(existing.Subscription.ToSubscription(customer), false);

            var body = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = productHandle,
                    payment_collection_method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
                },
                uniqueness_token = Token($"subscription:{customer.Reference}:{productHandle}")
            };
            var (result, created) = await _client.CreateAsync("subscriptions.json", body, FindExistingAsync, cancellationToken);
            if (result.Subscription?.Product?.Handle != productHandle ||
                result.Subscription.Product.ProductFamily?.Handle != _client.Family)
                throw new BillingException(BillingFailure.InvalidResponse);

            return new Enrollment(result.Subscription.ToSubscription(customer), created);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var result = await _client.LookupAsync(reference, ct);
        if (result == null)
        {
            // Identity has no first/last name. Use a neutral display label for the
            // required fields and the account's actual email for billing.
            var body = new
            {
                customer = new { reference, email, first_name = "eShop", last_name = "Shopper" },
                uniqueness_token = Token($"customer:{reference}")
            };
            (result, _) = await _client.CreateAsync("customers.json", body, () => _client.LookupAsync(reference, ct), ct);
        }

        return CheckCustomer(result, reference);
    }

    private static Customer CheckCustomer(CustomerResponse result, string reference)
    {
        if (result.Customer?.Reference != reference || result.Customer.Id <= 0)
            throw new BillingException(BillingFailure.InvalidResponse);

        return result.Customer;
    }

    private async Task<IEnumerable<SubscriptionResponse>> ListAsync(Customer customer, CancellationToken ct)
    {
        var items = await _client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        if (items.Any(item => item?.Subscription?.Customer != customer))
            throw new BillingException(BillingFailure.InvalidResponse);

        return items.Where(item => item.Subscription.Product?.ProductFamily?.Handle == _client.Family);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string Token(string operation) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operation)));
}
