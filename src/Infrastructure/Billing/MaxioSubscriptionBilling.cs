using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioSubscriptionBilling(MaxioClient client, EnrollmentLock enrollmentLock) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await client.ListProductsAsync(cancellationToken);
        return products.Where(p => p.ArchivedAt == null && !p.RequireCreditCard &&
                !string.IsNullOrWhiteSpace(p.Handle) && p.ProductFamily?.Handle == client.FamilyHandle &&
                p.ProductFamily.ArchivedAt == null)
            .Select(p => ToPlan(p, p.PriceInCents)).ToArray();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? [] : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        if (!plans.Any(p => p.Handle == productHandle)) throw new BillingException(BillingFailure.PlanNotFound);

        return await enrollmentLock.RunAsync(userId,
            () => EnrollAsync(CustomerReference(userId), email, productHandle, cancellationToken), cancellationToken);
    }

    private async Task<Enrollment> EnrollAsync(string reference, string email, string handle, CancellationToken ct)
    {
        var customer = await client.FindCustomerAsync(reference, ct);
        if (customer == null)
        {
            try
            {
                customer = await client.CreateCustomerAsync(reference, email, ct);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // A concurrent creator may have won Maxio's unique customer reference.
                customer = await client.FindCustomerAsync(reference, ct);
                if (customer == null) throw;
            }
        }

        async Task<ShopperSubscription?> FindExistingAsync() =>
            (await ReadSubscriptionsAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

        var existing = await FindExistingAsync();
        if (existing != null) return new Enrollment(existing, false);

        Subscription created;
        try
        {
            created = await client.CreateSubscriptionAsync(customer, handle, ct);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            existing = await FindExistingAsync();
            if (existing == null) throw;
            return new Enrollment(existing, false);
        }

        if (created.Product?.Handle != handle) throw new BillingException(BillingFailure.InvalidResponse);
        return new Enrollment(ToSubscription(created, customer), true);
    }

    private async Task<List<ShopperSubscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var result = new List<ShopperSubscription>();
        foreach (var item in await client.ListSubscriptionsAsync(customer.Id, ct))
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            // Maxio can also return subscriptions without products, or for other product families.
            if (subscription.Product == null) continue;
            var family = subscription.Product.ProductFamily?.Handle;
            if (string.IsNullOrWhiteSpace(family)) throw new BillingException(BillingFailure.InvalidResponse);
            if (family == client.FamilyHandle) result.Add(ToSubscription(subscription, customer));
        }
        return result;
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private ShopperSubscription ToSubscription(Subscription subscription, Customer customer)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) ||
            subscription.Customer?.Id != customer.Id || subscription.Customer.Reference != customer.Reference ||
            subscription.Product?.ProductFamily?.Handle != client.FamilyHandle)
            throw new BillingException(BillingFailure.InvalidResponse);

        var product = subscription.Product;
        return new ShopperSubscription(subscription.Id,
            ToPlan(product, subscription.ProductPriceInCents ?? product.PriceInCents), subscription.Currency,
            subscription.State, subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan ToPlan(Product product, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price == null || product.Interval is not > 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingFailure.InvalidResponse);

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, product.Interval.Value, product.IntervalUnit);
    }
}
