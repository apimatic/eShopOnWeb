using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionService : ISubscriptionService
{
    // Bound memory even as the number of customers grows. Different plans share the customer lock.
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _client;

    public MaxioSubscriptionService(MaxioClient client)
    {
        _client = client;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await _client.ReadSiteAsync(cancellationToken);
        var products = await _client.ListProductsAsync(cancellationToken);
        return products.Select(p => p.ToPlan(site.Currency)).ToList();
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer == null)
        {
            return Array.Empty<Subscription>();
        }

        var subscriptions = await _client.ListSubscriptionsAsync(customer, cancellationToken);
        return subscriptions.Select(s => s.ToSubscription()).ToList();
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string planHandle,
        CancellationToken cancellationToken)
    {
        var products = await _client.ListProductsAsync(cancellationToken);
        var product = products.FirstOrDefault(p => p.Handle == planHandle)
            ?? throw new BillingException(BillingFailure.UnknownPlan);
        var site = await _client.ReadSiteAsync(cancellationToken);
        // Validate the selected price and cadence before making any writes.
        var plan = product.ToPlan(site.Currency);

        var gate = Locks[(uint)userId.GetHashCode() % Locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customerReference = CustomerReference(userId);
            var reference = $"{customerReference}-{plan.Handle}";
            var customer = await EnsureCustomerAsync(customerReference, email, cancellationToken);
            var existing = await FindEnrollmentAsync(customer, plan.Handle, cancellationToken);
            if (existing != null)
            {
                return existing;
            }

            try
            {
                var subscription = await _client.CreateSubscriptionAsync(customer, plan.Handle, reference,
                    site, cancellationToken);
                return new Enrollment(subscription.ToSubscription(), true);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // A competing instance may have committed the same reference. Never replay a POST.
                return await FindEnrollmentAsync(customer, plan.Handle, cancellationToken)
                    ?? throw new BillingException(BillingFailure.Rejected);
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
        var existing = await _client.FindCustomerAsync(reference, token);
        if (existing != null)
        {
            return existing;
        }

        try
        {
            return await _client.CreateCustomerAsync(reference, email, token);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            return await _client.FindCustomerAsync(reference, token)
                ?? throw new BillingException(BillingFailure.Rejected);
        }
    }

    private async Task<Enrollment?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken token)
    {
        var subscriptions = await _client.ListSubscriptionsAsync(customer, token);
        var matches = subscriptions.Where(s => s.Product?.Handle == handle).ToList();
        if (matches.Count == 0)
        {
            return null;
        }

        var current = matches.FirstOrDefault(s =>
            s.State is not ("canceled" or "expired" or "failed_to_create" or "trial_ended"));
        if (current == null)
        {
            throw new BillingException(BillingFailure.ClosedSubscription);
        }

        return new Enrollment(current.ToSubscription(), false);
    }
}
