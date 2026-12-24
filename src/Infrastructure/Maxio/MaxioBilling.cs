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

public sealed class MaxioBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bounded stripes serialize double-clicks (including two different plans for a new customer).
    // Maxio references, not the lock or a local cache, identify records across processes.
    private static readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await client.ListProductsAsync(cancellationToken);
        var currency = await client.GetCurrencyAsync(cancellationToken);
        return products.Select(p => p.ToPlan(currency)).ToArray();
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? [] : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken)
    {
        var gate = _locks[(uint)customer.UserId.GetHashCode() % _locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var products = await client.ListProductsAsync(cancellationToken);
            if (!products.Any(p => p.Handle == planHandle)) throw new BillingException(BillingFailure.UnknownPlan);

            var owner = await EnsureCustomerAsync(customer, cancellationToken);
            var subscriptions = await ReadSubscriptionsAsync(owner, cancellationToken);
            var existing = FindCurrent(subscriptions, planHandle);
            if (existing != null) return new Enrollment(existing, false);

            // Retries use the same reference. A genuinely ended enrollment allows a fresh signup.
            var lastId = subscriptions.Where(s => s.Plan.Handle == planHandle).Max(s => (long?)s.Id);
            var key = Encoding.UTF8.GetBytes($"{owner.Reference}:{planHandle}:{lastId}");
            var reference = "eshop-" + Convert.ToHexString(SHA256.HashData(key))[..32];
            try
            {
                var response = await client.CreateSubscriptionAsync(owner, planHandle, reference, cancellationToken);
                var created = CheckOwner(response, owner);
                if (created.Product?.Handle != planHandle) throw new BillingException(BillingFailure.InvalidResponse);
                return new Enrollment(created.ToSubscription(), true);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // A concurrent writer may have won. Only return a verified match; never replay the POST.
                existing = FindCurrent(await ReadSubscriptionsAsync(owner, cancellationToken), planHandle);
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

    private async Task<Customer> EnsureCustomerAsync(BillingCustomer customer, CancellationToken ct)
    {
        var reference = CustomerReference(customer.UserId);
        var existing = await client.FindCustomerAsync(reference, ct);
        if (existing != null) return existing;
        try
        {
            return await client.CreateCustomerAsync(customer, reference, ct);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            existing = await client.FindCustomerAsync(reference, ct);
            if (existing == null) throw;
            return existing;
        }
    }

    private async Task<List<Subscription>> ReadSubscriptionsAsync(Customer owner, CancellationToken ct)
    {
        var rows = await client.ListSubscriptionsAsync(owner, ct);
        var subscriptions = new List<Subscription>();
        foreach (var row in rows)
        {
            var subscription = CheckOwner(row, owner);
            // The new Maxio catalog also permits subscriptions without an associated product.
            if (subscription.Product?.Handle == null) continue;
            if (subscription.Product.ProductFamily?.Handle is string family && family != client.FamilyHandle) continue;
            subscriptions.Add(subscription.ToSubscription());
        }
        return subscriptions;
    }

    private static MaxioSubscription CheckOwner(SubscriptionResponse? row, Customer owner)
    {
        var subscription = row?.Subscription;
        if (subscription?.Customer?.Id != owner.Id || subscription.Customer.Reference != owner.Reference)
            throw new BillingException(BillingFailure.InvalidResponse);
        return subscription;
    }

    private static Subscription? FindCurrent(IEnumerable<Subscription> subscriptions, string handle) =>
        subscriptions.FirstOrDefault(s => s.Plan.Handle == handle && s.State is not ("canceled" or "expired" or "failed_to_create"));
}
