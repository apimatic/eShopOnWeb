using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling : ISubscriptionBilling
{
    private readonly MaxioClient _client;
    private readonly MaxioRequestLimits _limits;
    private readonly string _family;
    private readonly bool _sandboxOnly;

    public MaxioBilling(MaxioClient client, MaxioRequestLimits limits, string family, bool sandboxOnly)
    {
        _client = client;
        _limits = limits;
        _family = family;
        _sandboxOnly = sandboxOnly;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken token)
    {
        var site = (await _client.GetAsync<SiteResponse>("site.json", token)).Site;
        if (string.IsNullOrWhiteSpace(site?.Currency) || (_sandboxOnly && !site.Test))
            throw new BillingException(BillingError.Unavailable);

        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var results = await _client.GetAsync<ProductResponse[]>(
                $"products.json?page={page}&per_page={pageSize}&include_archived=false", token);
            foreach (var row in results)
            {
                var product = row?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle == _family && !string.IsNullOrWhiteSpace(product.Handle)
                    && product.ArchivedAt == null && !product.RequireCreditCard)
                {
                    plans.Add(ToPlan(product, site.Currency));
                }
            }
            if (results.Length < pageSize)
                return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken token)
    {
        var customer = await FindCustomerAsync(userId, token);
        return customer == null ? Array.Empty<Subscription>() : await ReadSubscriptionsAsync(customer, token);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string planHandle, CancellationToken token)
    {
        var gate = _limits.ForCustomer(userId);
        await gate.WaitAsync(token);
        try
        {
            var plans = await ListPlansAsync(token);
            if (!plans.Any(plan => plan.Handle == planHandle))
                throw new BillingException(BillingError.InvalidPlan);

            var customer = await FindCustomerAsync(userId, token) ?? await CreateCustomerAsync(userId, email, token);
            var subscriptions = await ReadSubscriptionsAsync(customer, token);
            var previous = subscriptions.Where(s => s.Plan.Handle == planHandle).OrderByDescending(s => s.Id);
            var existing = previous.FirstOrDefault(IsCurrent);
            if (existing != null)
                return new Enrollment(existing, false);

            // Maxio rejects repeated tokens for 60 minutes, including across app instances.
            // A new enrollment after cancellation must have a different token.
            var key = TokenFor($"subscription:{customer.Id}:{planHandle}:{previous.FirstOrDefault()?.Id}");
            var body = new
            {
                subscription = new
                {
                    customer_id = customer.Id,
                    product_handle = planHandle,
                    payment_collection_method = "remittance",
                    reference = key
                },
                uniqueness_token = key
            };

            SubscriptionResponse result;
            try
            {
                result = await _client.PostAsync<SubscriptionResponse>("subscriptions.json", body, token);
            }
            catch (BillingException)
            {
                // A lost response or concurrent submission can mean the write already committed.
                var current = await ReadSubscriptionsAsync(customer, token);
                var found = current.FirstOrDefault(s => s.Plan.Handle == planHandle && IsCurrent(s));
                if (found != null)
                    return new Enrollment(found, false);
                throw;
            }

            var subscription = ToSubscription(result.Subscription, customer);
            if (subscription.Plan.Handle != planHandle)
                throw InvalidResponse();
            return new Enrollment(subscription, true);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer?> FindCustomerAsync(string userId, CancellationToken token)
    {
        var result = await _client.FindCustomerAsync(userId, token);
        return result == null ? null : VerifyCustomer(result.Customer, userId);
    }

    private async Task<Customer> CreateCustomerAsync(string userId, string email, CancellationToken token)
    {
        // ApplicationUser has no given or family name. Use a neutral billing label.
        var body = new
        {
            customer = new { reference = userId, email, first_name = "eShop", last_name = "Shopper" },
            uniqueness_token = TokenFor($"customer:{userId}")
        };
        try
        {
            var response = await _client.PostAsync<CustomerResponse>("customers.json", body, token);
            return VerifyCustomer(response.Customer, userId);
        }
        catch (BillingException)
        {
            var existing = await FindCustomerAsync(userId, token);
            if (existing != null)
                return existing;
            throw;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken token)
    {
        var results = await _client.GetAsync<SubscriptionResponse[]>(
            $"customers/{customer.Id}/subscriptions.json", token);
        var subscriptions = new List<Subscription>();
        foreach (var row in results)
        {
            var item = row?.Subscription ?? throw InvalidResponse();
            if (item.Product?.ProductFamily?.Handle == _family)
                subscriptions.Add(ToSubscription(item, customer));
        }
        return subscriptions;
    }

    private static Customer VerifyCustomer(Customer? customer, string userId) =>
        customer is { Id: > 0 } && customer.Reference == userId ? customer : throw InvalidResponse();

    private static bool IsCurrent(Subscription subscription) =>
        subscription.State is not ("canceled" or "expired" or "failed_to_create");

    private Subscription ToSubscription(MaxioSubscription? item, Customer customer)
    {
        if (item is not { Id: > 0 } || item.Customer?.Id != customer.Id ||
            item.Customer.Reference != customer.Reference || item.Product?.ProductFamily?.Handle != _family ||
            string.IsNullOrWhiteSpace(item.State))
            throw InvalidResponse();

        return new Subscription(item.Id, ToPlan(item.Product, item.Currency, item.ProductPriceInCents),
            item.State, item.NextAssessmentAt ?? item.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan ToPlan(Product product, string currency, long? subscribedPrice = null)
    {
        var price = subscribedPrice ?? product.PriceInCents;
        if (price == null || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit) ||
            string.IsNullOrWhiteSpace(product.Name) || string.IsNullOrWhiteSpace(product.Handle) ||
            string.IsNullOrWhiteSpace(currency))
            throw InvalidResponse();

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency,
            product.Interval, product.IntervalUnit);
    }

    private static string TokenFor(string value) =>
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16)).ToString();

    private static BillingException InvalidResponse() => new(BillingError.InvalidResponse);
}
