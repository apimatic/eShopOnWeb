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

public sealed class MaxioSubscriptionBilling(MaxioClient client) : ISubscriptionBilling
{
    // Serialize a shopper's check/create sequence across request scopes without retaining user IDs.
    private static readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int size = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await client.ProductsAsync(page, size, cancellationToken);
            foreach (var row in products)
            {
                var product = row?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ArchivedAt != null || product.RequireCreditCard || string.IsNullOrWhiteSpace(product.Handle) ||
                    product.ProductFamily?.Handle != client.FamilyHandle) continue;

                if (product.PriceInCents == null || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit) ||
                    string.IsNullOrWhiteSpace(product.Name)) throw new BillingException(BillingFailure.InvalidResponse);

                plans.Add(new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value, product.Interval, product.IntervalUnit));
            }
            if (products.Length < size) return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = _gates[(uint)userId.GetHashCode() % _gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            if (!plans.Any(plan => plan.ProductHandle == productHandle)) throw new BillingException(BillingFailure.UnknownPlan);

            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var subscriptions = await ReadSubscriptionsAsync(customer, cancellationToken);
            var existing = subscriptions.FirstOrDefault(s => s.ProductHandle == productHandle);
            if (existing != null) return new Enrollment(existing, false);

            // A stable external reference also covers retries after an uncertain POST outcome.
            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{customer.Reference}:{productHandle}"));
            var reference = "eshop-" + Convert.ToHexString(key);
            try
            {
                var response = await client.CreateSubscriptionAsync(customer.Id, productHandle, reference, cancellationToken);
                var subscription = Map(response.Subscription, customer);
                if (subscription.ProductHandle != productHandle || response.Subscription.Reference != reference)
                    throw new BillingException(BillingFailure.InvalidResponse);
                return new Enrollment(subscription, true);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // A concurrent writer may have won the reference. Re-read, never blindly retry a write.
                subscriptions = await ReadSubscriptionsAsync(customer, cancellationToken);
                existing = subscriptions.FirstOrDefault(s => s.ProductHandle == productHandle);
                if (existing == null) throw;
                return new Enrollment(existing, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var customer = await client.FindCustomerAsync(reference, ct);
        if (customer != null && (customer.Id <= 0 || customer.Reference != reference))
            throw new BillingException(BillingFailure.InvalidResponse);
        return customer;
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(reference, ct);
        if (existing != null) return existing;
        try
        {
            var result = await client.CreateCustomerAsync(reference, email, ct);
            if (result.Customer is not { Id: > 0 } || result.Customer.Reference != reference)
                throw new BillingException(BillingFailure.InvalidResponse);
            return result.Customer;
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            existing = await FindCustomerAsync(reference, ct);
            if (existing == null) throw;
            return existing;
        }
    }

    private async Task<List<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var rows = await client.SubscriptionsAsync(customer.Id, ct);
        var results = new List<Subscription>();
        foreach (var row in rows)
        {
            var item = row?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            // Maxio also supports productless subscriptions, which aren't eShop plans.
            if (item.Product == null || item.Product.ProductFamily?.Handle != client.FamilyHandle) continue;
            results.Add(Map(item, customer));
        }
        return results;
    }

    private Subscription Map(MaxioSubscription item, Customer customer)
    {
        if (item == null || item.Id <= 0 || item.Customer != customer || item.Product?.ProductFamily?.Handle != client.FamilyHandle ||
            string.IsNullOrWhiteSpace(item.State) || string.IsNullOrWhiteSpace(item.Currency) || item.ProductPriceInCents == null ||
            string.IsNullOrWhiteSpace(item.Product.Handle) || string.IsNullOrWhiteSpace(item.Product.Name))
            throw new BillingException(BillingFailure.InvalidResponse);

        return new Subscription(item.Id, item.Product.Handle, item.Product.Name, item.ProductPriceInCents.Value,
            item.Currency, item.State, item.NextAssessmentAt);
    }
}
