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

public class MaxioSubscriptionBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bound lock storage and serialize double-clicks locally. Maxio's unique references
    // are the durable guard across processes and after an ambiguous network failure.
    private static readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        return await GetPlansAsync(site.Currency, cancellationToken);
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await GetSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Subscription> SubscribeAsync(string userId, string email, string planHandle, CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var plans = await GetPlansAsync(site.Currency, cancellationToken);
        if (!plans.Any(p => p.Handle == planHandle))
        {
            throw new BillingException(BillingError.PlanNotFound);
        }

        var gate = _gates[(uint)userId.GetHashCode() % _gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var existing = await GetSubscriptionsAsync(customer, cancellationToken);
            return existing.FirstOrDefault(s => s.Plan.Handle == planHandle)
                ?? await EnrollAsync(customer, planHandle, site, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Subscription> EnrollAsync(Customer customer, string planHandle, Site site, CancellationToken token)
    {
        var key = Encoding.UTF8.GetBytes($"{customer.Reference}\n{client.FamilyHandle}\n{planHandle}");
        var reference = "eshop-" + Convert.ToHexString(SHA256.HashData(key));
        var body = new
        {
            subscription = new
            {
                reference,
                customer_id = customer.Id,
                product_handle = planHandle,
                payment_collection_method = site.RelationshipInvoicingEnabled == false ? "invoice" : "remittance"
            }
        };
        try
        {
            var response = await client.PostAsync<SubscriptionResponse>("subscriptions.json", body, token);
            var subscription = response.Subscription;
            if (subscription?.Reference != reference || subscription.Product?.Handle != planHandle ||
                subscription.Product.ProductFamily?.Handle != client.FamilyHandle)
            {
                throw new BillingException(BillingError.InvalidResponse);
            }
            return ToSubscription(subscription, customer);
        }
        catch (BillingException ex) when (ex.Error == BillingError.Rejected)
        {
            // Another instance may have won the race. Never replay the write blindly.
            var current = await GetSubscriptionsAsync(customer, token);
            var match = current.FirstOrDefault(s => s.Plan.Handle == planHandle);
            if (match == null) throw;
            return match;
        }
    }

    private async Task<Site> GetSiteAsync(CancellationToken token)
    {
        var result = await client.GetAsync<SiteResponse>("site.json", token);
        if (string.IsNullOrWhiteSpace(result.Site?.Currency)) throw new BillingException(BillingError.InvalidResponse);
        return result.Site;
    }

    private async Task<List<SubscriptionPlan>> GetPlansAsync(string currency, CancellationToken token)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(client.FamilyHandle);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await client.GetAsync<ProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}", token);
            foreach (var item in products)
            {
                var product = item?.Product;
                if (string.IsNullOrWhiteSpace(product?.ProductFamily?.Handle))
                {
                    throw new BillingException(BillingError.InvalidResponse);
                }
                if (product.ProductFamily.Handle == client.FamilyHandle && product.ArchivedAt == null &&
                    product.RequireCreditCard == false && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    plans.Add(ToPlan(product, currency));
                }
            }
            if (products.Length < pageSize) return plans;
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var result = await client.FindCustomerAsync(reference, token);
        return result == null ? null : VerifyCustomer(result.Customer, reference);
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken token)
    {
        var existing = await FindCustomerAsync(reference, token);
        if (existing != null) return existing;

        // Identity has no given/family names. Supply a neutral display label for Maxio's required fields.
        var body = new { customer = new { reference, email, first_name = "eShop", last_name = "Customer" } };
        try
        {
            var result = await client.PostAsync<CustomerResponse>("customers.json", body, token);
            return VerifyCustomer(result.Customer, reference);
        }
        catch (BillingException ex) when (ex.Error == BillingError.Rejected)
        {
            existing = await FindCustomerAsync(reference, token);
            if (existing == null) throw;
            return existing;
        }
    }

    private static Customer VerifyCustomer(Customer customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw new BillingException(BillingError.InvalidResponse);

    private async Task<List<Subscription>> GetSubscriptionsAsync(Customer customer, CancellationToken token)
    {
        var results = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", token);
        var subscriptions = new List<Subscription>();
        foreach (var result in results)
        {
            // A malformed response must not be mistaken for no prior enrollment.
            if (string.IsNullOrWhiteSpace(result?.Subscription?.Product?.ProductFamily?.Handle))
            {
                throw new BillingException(BillingError.InvalidResponse);
            }
            if (result.Subscription.Product.ProductFamily.Handle == client.FamilyHandle)
            {
                subscriptions.Add(ToSubscription(result.Subscription, customer));
            }
        }
        return subscriptions;
    }

    private static Subscription ToSubscription(MaxioSubscription subscription, Customer customer)
    {
        if (subscription.Id <= 0 || subscription.Customer != customer || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw new BillingException(BillingError.InvalidResponse);
        }
        return new Subscription(subscription.Id, ToPlan(subscription.Product, subscription.Currency),
            subscription.State, subscription.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(Product product, string currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents == null || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit) ||
            string.IsNullOrWhiteSpace(currency))
        {
            throw new BillingException(BillingError.InvalidResponse);
        }
        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value, currency,
            product.Interval, product.IntervalUnit);
    }
}
