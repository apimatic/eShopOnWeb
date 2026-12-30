using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionBilling(MaxioClient client) : ISubscriptionBilling
{
    // Serialize signups for the same shopper (including different plans). Fixed stripes
    // bound memory. The durable identity and enrollment references live in Maxio.
    private static readonly SemaphoreSlim[] SignupLocks = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await client.ListProductsAsync(cancellationToken);
        var currency = (await client.ReadSiteAsync(cancellationToken)).Currency;
        return products.Select(p => p.ToPlan(currency)).ToList();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId,
        CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? [] : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var gate = SignupLocks[(uint)StringComparer.Ordinal.GetHashCode(userId) % SignupLocks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle))
            {
                throw new BillingException(BillingFailure.PlanUnavailable);
            }

            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            async Task<ShopperSubscription?> FindExistingAsync() =>
                (await ReadSubscriptionsAsync(customer, cancellationToken))
                    .FirstOrDefault(s => s.ProductHandle == productHandle);

            var existing = await FindExistingAsync();
            if (existing != null)
            {
                return new Enrollment(existing, false);
            }

            try
            {
                var created = await client.CreateSubscriptionAsync(customer.Id, productHandle, cancellationToken);
                var subscription = MapSubscription(created, customer);
                if (subscription.ProductHandle != productHandle)
                {
                    throw new BillingException(BillingFailure.InvalidResponse);
                }
                return new Enrollment(subscription, true);
            }
            catch (BillingException)
            {
                // Another instance may have won the race, or the response may have
                // been lost after Maxio committed. Never blindly repeat the POST.
                existing = await FindExistingAsync();
                if (existing == null)
                {
                    throw;
                }
                return new Enrollment(existing, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken token)
    {
        var customer = await client.FindCustomerAsync(reference, token);
        if (customer != null)
        {
            return customer;
        }
        try
        {
            return await client.CreateCustomerAsync(reference, email, token);
        }
        catch (BillingException)
        {
            customer = await client.FindCustomerAsync(reference, token);
            if (customer == null)
            {
                throw;
            }
            return customer;
        }
    }

    private async Task<List<ShopperSubscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken token)
    {
        var results = await client.ListSubscriptionsAsync(customer.Id, token);
        var subscriptions = new List<ShopperSubscription>();
        foreach (var item in results)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            // The new Maxio catalog also permits productless subscriptions.
            if (!string.IsNullOrWhiteSpace(subscription.Product?.Handle))
            {
                subscriptions.Add(MapSubscription(subscription, customer));
            }
        }
        return subscriptions;
    }

    private static ShopperSubscription MapSubscription(Subscription subscription, Customer customer)
    {
        if (subscription == null || subscription.Id <= 0 || subscription.Customer?.Id != customer.Id ||
            subscription.Customer.Reference != customer.Reference || subscription.Product is not { } product ||
            string.IsNullOrWhiteSpace(subscription.State))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        var plan = product.ToPlan(subscription.Currency, subscription.ProductPriceInCents);
        return new ShopperSubscription(subscription.Id, plan.Handle, plan.Name, plan.PriceInCents, plan.Currency,
            plan.Interval, plan.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }
}
