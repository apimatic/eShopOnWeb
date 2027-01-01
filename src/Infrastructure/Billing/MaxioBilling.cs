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

public sealed class MaxioBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bound memory regardless of shopper count. Maxio's uniqueness tokens also cover other hosts.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
        (await ReadCatalogAsync(cancellationToken)).Plans;

    private async Task<(Site Site, List<SubscriptionPlan> Plans)> ReadCatalogAsync(CancellationToken ct)
    {
        var site = (await client.GetAsync<SiteResponse>("site.json", ct)).Site;
        if (string.IsNullOrWhiteSpace(site?.Currency))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        const int pageSize = 200;
        var family = Uri.EscapeDataString(client.FamilyHandle);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await client.GetAsync<ProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}", ct);
            foreach (var item in products)
            {
                if (item?.Product is { ArchivedAt: null, RequireCreditCard: false } product
                    && IsFamilyPlan(product))
                {
                    plans.Add(ToPlan(product, product.PriceInCents, site.Currency));
                }
            }
            if (products.Length < pageSize)
            {
                return (site, plans);
            }
        }
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(
        string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? [] : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (site, plans) = await ReadCatalogAsync(cancellationToken);
            if (!plans.Any(p => p.ProductHandle == productHandle))
            {
                throw new BillingException(BillingFailure.PlanUnavailable);
            }

            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var current = await ReadSubscriptionsAsync(customer, cancellationToken);
            var existing = FindEnrollment(current, productHandle);
            if (existing != null)
            {
                return new Enrollment(existing, false);
            }

            // A terminated subscription starts a new enrollment cycle. Retries within it share a token.
            var previousId = current.Where(s => s.Plan.ProductHandle == productHandle)
                .Select(s => s.Id).DefaultIfEmpty().Max();
            var body = new
            {
                subscription = new
                {
                    customerId = customer.Id,
                    productHandle,
                    paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
                },
                uniquenessToken = Token($"subscribe:{customer.Id}:{productHandle}:{previousId}")
            };

            try
            {
                var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
                var created = ToSubscription(result.Subscription, customer);
                if (created?.Plan.ProductHandle != productHandle || created.State == "failed_to_create")
                {
                    throw new BillingException(BillingFailure.InvalidResponse);
                }
                return new Enrollment(created, true);
            }
            catch (BillingException ex) when (IsConflict(ex))
            {
                // A duplicate response alone does not prove that the other signup succeeded.
                var refreshed = await ReadSubscriptionsAsync(customer, cancellationToken);
                var winner = FindEnrollment(refreshed, productHandle);
                if (winner == null) throw;
                return new Enrollment(winner, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static ShopperSubscription? FindEnrollment(IEnumerable<ShopperSubscription> subscriptions, string handle) =>
        subscriptions.FirstOrDefault(s => s.Plan.ProductHandle == handle
            && s.State is not ("canceled" or "expired" or "failed_to_create"));

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string Token(string operation) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operation)));

    private static bool IsConflict(BillingException ex) =>
        ex.Failure is BillingFailure.EnrollmentPending or BillingFailure.EnrollmentRejected;

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await client.FindCustomerAsync(reference, ct);
        return result == null ? null : ValidateCustomer(result.Customer, reference);
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(reference, ct);
        if (customer != null) return customer;

        // Identity stores an email but no given or family name. Maxio requires both name fields.
        var body = new
        {
            customer = new { firstName = "eShop", lastName = "Shopper", email, reference },
            uniquenessToken = Token($"customer:{reference}")
        };
        try
        {
            var result = await client.PostAsync<CustomerResponse>("customers.json", body, ct);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (BillingException ex) when (IsConflict(ex))
        {
            var winner = await FindCustomerAsync(reference, ct);
            if (winner == null) throw;
            return winner;
        }
    }

    private static Customer ValidateCustomer(Customer customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<List<ShopperSubscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var items = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<ShopperSubscription>();
        foreach (var item in items)
        {
            var subscription = ToSubscription(item?.Subscription, customer);
            if (subscription != null) subscriptions.Add(subscription);
        }
        return subscriptions;
    }

    private ShopperSubscription? ToSubscription(Subscription? subscription, Customer owner)
    {
        if (subscription == null || subscription.Customer != owner || subscription.Id <= 0
            || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        if (subscription.Product is not { } product || !IsFamilyPlan(product)) return null;

        // The subscription can retain its original price after the catalog price changes.
        var plan = ToPlan(product, subscription.ProductPriceInCents, subscription.Currency);
        return new ShopperSubscription(subscription.Id, plan, subscription.State, subscription.NextAssessmentAt);
    }

    private bool IsFamilyPlan(Product product) =>
        product.ProductFamily?.Handle == client.FamilyHandle && !string.IsNullOrWhiteSpace(product.Handle);

    private static SubscriptionPlan ToPlan(Product product, long? price, string currency)
    {
        if (price == null || string.IsNullOrWhiteSpace(product.Name) || string.IsNullOrWhiteSpace(currency)
            || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        return new SubscriptionPlan(product.Handle!, product.Name, price.Value, currency, product.Interval, product.IntervalUnit);
    }
}
