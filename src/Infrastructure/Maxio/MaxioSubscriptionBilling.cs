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
    // Bounded locks serialize double clicks, including simultaneous signups for different
    // products by a new customer. No billing data or success flags are cached locally.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await client.ListProductsAsync(page, pageSize, cancellationToken);
            foreach (var entry in products)
            {
                var product = entry?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle == client.FamilyHandle && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(ToPlan(product));
            }

            if (products.Length < pageSize)
                return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ListAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        if (!plans.Any(p => p.Handle == planHandle))
            throw new BillingException(BillingFailure.UnknownPlan);

        var reference = CustomerReference(subscriber.UserId);
        var gate = Gates[(uint)reference.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await FindCustomerAsync(reference, cancellationToken)
                ?? await CreateCustomerAsync(reference, subscriber, cancellationToken);

            // A retry after a lost response must return the original subscription, including
            // non-active states. Reactivation is a separate operation.
            var existing = await FindPlanAsync(customer, planHandle, cancellationToken);
            if (existing != null)
                return new Enrollment(existing, false);

            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{reference}:{planHandle}"));
            // Cardless enrollment requires invoicing even when the site defaults to automatic collection.
            var request = new CreateSubscription(customer.Id, planHandle, $"eshop-{Convert.ToHexString(key)}", "remittance");
            try
            {
                var created = await client.CreateSubscriptionAsync(request, cancellationToken);
                if (created?.Product?.Handle != planHandle || created.Product.ProductFamily?.Handle != client.FamilyHandle)
                    throw InvalidResponse();

                return new Enrollment(ToSubscription(created, customer), true);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // Another instance may have just enrolled this customer. Only a matching
                // subscription in Maxio can turn a rejection into a successful replay.
                existing = await FindPlanAsync(customer, planHandle, cancellationToken);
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
            throw InvalidResponse();
        return customer;
    }

    private async Task<Customer> CreateCustomerAsync(string reference, Subscriber shopper, CancellationToken ct)
    {
        try
        {
            var customer = await client.CreateCustomerAsync(
                new CreateCustomer(reference, shopper.Email, shopper.FirstName, shopper.LastName), ct);
            if (customer == null || customer.Id <= 0 || customer.Reference != reference)
                throw InvalidResponse();
            return customer;
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            var winner = await FindCustomerAsync(reference, ct);
            if (winner == null) throw;
            return winner;
        }
    }

    private async Task<Subscription?> FindPlanAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ListAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<IReadOnlyList<Subscription>> ListAsync(Customer customer, CancellationToken ct)
    {
        var entries = await client.ListSubscriptionsAsync(customer.Id, ct);
        var result = new List<Subscription>();
        foreach (var entry in entries)
        {
            var subscription = entry?.Subscription ?? throw InvalidResponse();
            // The new Maxio catalog permits productless subscriptions.
            if (subscription.Product?.ProductFamily?.Handle == client.FamilyHandle &&
                !string.IsNullOrWhiteSpace(subscription.Product.Handle))
                result.Add(ToSubscription(subscription, customer));
        }
        return result;
    }

    private static Subscription ToSubscription(MaxioSubscription value, Customer customer)
    {
        if (value.Id <= 0 || value.Customer?.Id != customer.Id || value.Customer.Reference != customer.Reference ||
            string.IsNullOrWhiteSpace(value.State) || value.Product == null)
            throw InvalidResponse();

        return new Subscription(value.Id, ToPlan(value.Product, value.ProductPriceInCents), value.Currency,
            value.State, value.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(Product product, long? subscribedPrice = null)
    {
        var price = subscribedPrice ?? product.PriceInCents;
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price == null || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw InvalidResponse();

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, product.Interval, product.IntervalUnit);
    }

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);
}
