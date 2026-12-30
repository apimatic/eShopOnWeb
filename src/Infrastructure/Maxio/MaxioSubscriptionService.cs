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

public sealed class MaxioSubscriptionService : ISubscriptionService
{
    // Bounded stripes avoid retaining a semaphore for every shopper ever seen.
    // Lock the customer, not just the product. Two plans can share a first signup.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioClient _client;

    public MaxioSubscriptionService(MaxioClient client)
    {
        _client = client;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _client.ListProductsAsync(cancellationToken);
        return products.Where(p => p.ArchivedAt == null && !p.RequireCreditCard &&
                !string.IsNullOrWhiteSpace(p.Handle) && InFamily(p))
            .Select(p => ToPlan(p, p.PriceInCents)).ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<SubscriptionDetails>() : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        if (!plans.Any(plan => plan.Handle == productHandle))
        {
            throw new BillingException(BillingFailure.UnknownPlan);
        }

        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var subscriptions = await ReadSubscriptionsAsync(customer, cancellationToken);
            var existing = CurrentPlan(subscriptions, productHandle);
            if (existing != null)
            {
                return new Enrollment(existing, false);
            }

            // A replay uses the same reference, including after a lost POST response.
            // A genuinely new signup after expiration or cancellation gets a new one.
            var previousId = subscriptions.Where(s => s.Plan.Handle == productHandle)
                .Select(s => s.Id).DefaultIfEmpty().Max();
            var key = Encoding.UTF8.GetBytes($"{customer.Id}:{previousId}:{productHandle}");
            var reference = "eshop-" + Convert.ToHexString(SHA256.HashData(key));
            try
            {
                var result = await _client.CreateSubscriptionAsync(customer.Id, productHandle, reference, cancellationToken);
                var created = ReadDetails(result, customer);
                if (created == null || created.Plan.Handle != productHandle)
                {
                    throw new BillingException(BillingFailure.InvalidResponse);
                }

                return new Enrollment(created, true);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // Another instance may have won the race. Reconcile without replaying a POST.
                existing = CurrentPlan(await ReadSubscriptionsAsync(customer, cancellationToken), productHandle);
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
        var customer = await _client.FindCustomerAsync(reference, token);
        if (customer != null)
        {
            return customer;
        }

        try
        {
            return await _client.CreateCustomerAsync(reference, email, token);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            customer = await _client.FindCustomerAsync(reference, token);
            if (customer == null)
            {
                throw;
            }
            return customer;
        }
    }

    private static SubscriptionDetails? CurrentPlan(IEnumerable<SubscriptionDetails> subscriptions, string handle) =>
        subscriptions.FirstOrDefault(s => s.Plan.Handle == handle &&
            s.State is not ("canceled" or "expired" or "failed_to_create"));

    private async Task<SubscriptionDetails[]> ReadSubscriptionsAsync(Customer customer, CancellationToken token)
    {
        var entries = await _client.ListSubscriptionsAsync(customer.Id, token);
        return entries.Select(entry => ReadDetails(entry, customer)).OfType<SubscriptionDetails>().ToArray();
    }

    private SubscriptionDetails? ReadDetails(SubscriptionResponse? entry, Customer customer)
    {
        var subscription = entry?.Subscription;
        if (subscription == null || subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) ||
            subscription.Customer?.Id != customer.Id ||
            (subscription.Customer.Reference != null && subscription.Customer.Reference != customer.Reference))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        // Maxio also supports productless subscriptions outside this plan-based flow.
        var product = subscription.Product;
        if (product == null || !InFamily(product))
        {
            return null;
        }

        var plan = ToPlan(product, subscription.ProductPriceInCents ?? product.PriceInCents);
        return new SubscriptionDetails(subscription.Id, plan, subscription.Currency,
            subscription.State, subscription.NextAssessmentAt);
    }

    private bool InFamily(Product product) =>
        product.ProductFamily?.Handle == null || product.ProductFamily.Handle == _client.FamilyHandle;

    private static SubscriptionPlan ToPlan(Product product, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price == null || product.Interval is not > 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, product.Interval.Value, product.IntervalUnit);
    }
}
