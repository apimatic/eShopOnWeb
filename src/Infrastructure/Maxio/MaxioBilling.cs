using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling(MaxioApi api, EnrollmentLock enrollmentLock) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await api.ListProductsAsync(cancellationToken);
        return products.Where(p => p.ProductFamily?.Handle == api.FamilyHandle && p.ProductFamily.ArchivedAt == null
                && p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle)
                && !p.RequireCreditCard && !p.RequireBillingAddress && !p.RequireShippingAddress)
            .Select(p => ToPlan(p, p.PriceInCents)).ToList();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(userId, cancellationToken);
        return customer == null ? [] : await ReadAccountAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        // Check the same allowlist as browse before creating even a customer.
        var plans = await ListPlansAsync(cancellationToken);
        if (!plans.Any(p => p.ProductHandle == productHandle))
            throw new BillingException(BillingFailure.UnknownPlan);

        return await enrollmentLock.RunAsync(userId, async () =>
        {
            var customer = await FindCustomerAsync(userId, cancellationToken)
                ?? await CreateCustomerAsync(userId, email, cancellationToken);
            var account = await ReadAccountAsync(customer, cancellationToken);
            var existing = Current(account, productHandle);
            if (existing != null) return new Enrollment(existing, false);

            // Stable across retries; a completed cancellation/expiry permits a new enrollment.
            var previousId = account.Where(s => s.Plan.ProductHandle == productHandle).Select(s => s.Id).DefaultIfEmpty().Max();
            var reference = $"eshop-{customer.Id}-{previousId}-{productHandle}";
            Subscription created;
            try
            {
                created = await api.CreateSubscriptionAsync(customer.Id, productHandle, reference, cancellationToken);
            }
            catch (BillingException)
            {
                // A lost response or duplicate rejection can mean Maxio already committed. Never retry a POST blindly.
                var recovered = Current(await ReadAccountAsync(customer, cancellationToken), productHandle);
                if (recovered == null) throw;
                return new Enrollment(recovered, false);
            }

            if (created.Product?.Handle != productHandle || created.Product.ProductFamily?.Handle != api.FamilyHandle)
                throw new BillingException(BillingFailure.InvalidResponse);
            return new Enrollment(ToSubscription(created, customer), true);
        }, cancellationToken);
    }

    private static ShopperSubscription? Current(IEnumerable<ShopperSubscription> account, string handle) =>
        account.FirstOrDefault(s => s.Plan.ProductHandle == handle && s.State is not ("canceled" or "expired" or "failed_to_create"));

    private async Task<Customer?> FindCustomerAsync(string userId, CancellationToken token)
    {
        var customer = await api.LookupCustomerAsync($"eshop-{userId}", token);
        if (customer != null && (customer.Id <= 0 || customer.Reference != $"eshop-{userId}"))
            throw new BillingException(BillingFailure.InvalidResponse);
        return customer;
    }

    private async Task<Customer> CreateCustomerAsync(string userId, string email, CancellationToken token)
    {
        var reference = $"eshop-{userId}";
        Customer customer;
        try
        {
            customer = await api.CreateCustomerAsync(reference, email, token);
        }
        catch (BillingException)
        {
            var recovered = await FindCustomerAsync(userId, token);
            if (recovered == null) throw;
            return recovered;
        }
        if (customer.Id <= 0 || customer.Reference != reference)
            throw new BillingException(BillingFailure.InvalidResponse);
        return customer;
    }

    private async Task<List<ShopperSubscription>> ReadAccountAsync(Customer customer, CancellationToken token)
    {
        var items = await api.ListCustomerSubscriptionsAsync(customer.Id, token);
        var account = new List<ShopperSubscription>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            // Component-only subscriptions have no product and are not shop plans.
            if (subscription.Product == null) continue;
            if (string.IsNullOrWhiteSpace(subscription.Product.ProductFamily?.Handle))
                throw new BillingException(BillingFailure.InvalidResponse);
            if (subscription.Product.ProductFamily.Handle == api.FamilyHandle)
                account.Add(ToSubscription(subscription, customer));
        }
        return account;
    }

    private static ShopperSubscription ToSubscription(Subscription subscription, Customer customer)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) || subscription.Product == null ||
            subscription.Customer?.Id != customer.Id || subscription.Customer.Reference != customer.Reference)
            throw new BillingException(BillingFailure.InvalidResponse);

        var plan = ToPlan(subscription.Product, subscription.ProductPriceInCents ?? subscription.Product.PriceInCents);
        return new ShopperSubscription(subscription.Id, plan, subscription.Currency, subscription.State,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static SubscriptionPlan ToPlan(Product product, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price == null || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingFailure.InvalidResponse);
        return new SubscriptionPlan(product.Handle, product.Name, price.Value, product.Interval, product.IntervalUnit);
    }
}
