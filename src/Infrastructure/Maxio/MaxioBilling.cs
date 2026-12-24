using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling(MaxioClient client, EnrollmentLock enrollmentLock) : ISubscriptionBilling
{
    private static string CustomerReference(string userId) => $"eshop-{userId}";

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (int page = 1; ; page++)
        {
            var products = await client.ProductsAsync(page, pageSize, cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle == client.FamilyHandle && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    plans.Add(product.ToPlan());
                }
            }
            if (products.Length < pageSize) return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await client.FindCustomerAsync(reference, cancellationToken);
        if (customer == null) return Array.Empty<Subscription>();
        return await ReadSubscriptionsAsync(ValidateCustomer(customer, reference), cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        // Never trust a caller-supplied price or a handle outside the public family.
        var plans = await ListPlansAsync(cancellationToken);
        if (!plans.Any(p => p.Handle == productHandle)) throw new BillingException(BillingFailure.UnknownPlan);

        var reference = CustomerReference(userId);
        return await enrollmentLock.RunAsync(reference, async () =>
        {
            var customer = await EnsureCustomerAsync(reference, email, cancellationToken);
            var subscriptions = await ReadSubscriptionsAsync(customer, cancellationToken);
            var existing = Current(subscriptions, productHandle);
            if (existing != null) return new Enrollment(existing, false);

            // Same logical signup on retries, but a new reference after a terminal subscription.
            var previous = subscriptions.Where(s => s.Plan.Handle == productHandle).Max(s => (long?)s.Id);
            var signup = $"{reference}-{productHandle}-{previous ?? 0}";
            try
            {
                // Once the write starts, keep the lock until Maxio replies (bounded by the HTTP timeout),
                // even if the shopper navigates away or the browser aborts the first click.
                cancellationToken.ThrowIfCancellationRequested();
                var created = await client.CreateSubscriptionAsync(customer.Id, productHandle, signup, CancellationToken.None);
                if (created.State == "failed_to_create") throw new BillingException(BillingFailure.Rejected);
                if (created.Product?.Handle != productHandle || created.Product.ProductFamily?.Handle != client.FamilyHandle)
                    throw new BillingException(BillingFailure.InvalidResponse);
                return new Enrollment(created.ToSubscription(customer), true);
            }
            catch (BillingException)
            {
                // A competing write or lost response may have succeeded. Reconcile, never retry a POST blindly.
                var recovered = Current(await ReadSubscriptionsAsync(customer, cancellationToken), productHandle);
                if (recovered == null) throw;
                return new Enrollment(recovered, false);
            }
        }, cancellationToken);
    }

    private static Subscription? Current(IEnumerable<Subscription> subscriptions, string handle) =>
        subscriptions.FirstOrDefault(s => s.Plan.Handle == handle && s.State is not ("canceled" or "expired" or "failed_to_create"));

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken token)
    {
        var customer = await client.FindCustomerAsync(reference, token);
        if (customer == null)
        {
            try
            {
                customer = await client.CreateCustomerAsync(reference, email, token);
            }
            catch (BillingException)
            {
                customer = await client.FindCustomerAsync(reference, token);
                if (customer == null) throw;
            }
        }
        return ValidateCustomer(customer, reference);
    }

    private static Customer ValidateCustomer(Customer customer, string reference) =>
        customer.Id > 0 && customer.Reference == reference ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<List<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken token)
    {
        var result = new List<Subscription>();
        foreach (var item in await client.SubscriptionsAsync(customer.Id, token))
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            // Component-only subscriptions can legitimately have no product.
            if (subscription.Product == null) continue;
            if (string.IsNullOrWhiteSpace(subscription.Product.ProductFamily?.Handle))
                throw new BillingException(BillingFailure.InvalidResponse);
            if (subscription.Product.ProductFamily.Handle == client.FamilyHandle)
                result.Add(subscription.ToSubscription(customer));
        }
        return result;
    }
}
