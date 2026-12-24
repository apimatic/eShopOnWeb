using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling : ISubscriptionBilling
{
    // Bound lock memory independently of account count. Serialize even different plans for one customer.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _client;
    private readonly string _family;

    public MaxioBilling(MaxioClient client, IOptions<MaxioOptions> options)
    {
        _client = client;
        _family = options.Value.ProductFamilyHandle!;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int perPage = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await _client.ListProductsAsync(_family, page, perPage, cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(ToPlan(product));
            }
            if (products.Length < perPage) return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer == null) return Array.Empty<Subscription>();
        return await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);
        if (!plans.Any(p => p.ProductHandle == productHandle)) return null;

        var gate = Gates[(uint)StringComparer.Ordinal.GetHashCode(userId) % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            return await EnrollAsync(customer, productHandle, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(reference, ct);
        if (customer != null) return customer;

        try
        {
            customer = await _client.CreateCustomerAsync(reference, email, ct);
            ValidateCustomer(customer, reference);
            return customer;
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            // A competing instance may have won the unique customer reference.
            customer = await FindCustomerAsync(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    private async Task<Enrollment> EnrollAsync(Customer customer, string handle, CancellationToken ct)
    {
        async Task<Subscription?> ExistingAsync() => (await ReadSubscriptionsAsync(customer, ct))
            .FirstOrDefault(s => s.Plan.ProductHandle == handle);

        var existing = await ExistingAsync();
        if (existing != null) return new Enrollment(existing, false);

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{customer.Reference}:{handle}")));
        ct.ThrowIfCancellationRequested();
        try
        {
            // Keep the gate until the response or HTTP timeout, even if the browser disconnects.
            var result = await _client.CreateSubscriptionAsync(customer.Id, handle, key, CancellationToken.None);
            var subscription = ToSubscription(result, customer);
            if (subscription?.Plan.ProductHandle != handle) throw InvalidResponse();
            return new Enrollment(subscription, true);
        }
        catch (BillingException ex) when (ex.Failure != BillingFailure.InvalidResponse)
        {
            // A duplicate rejection or lost response may still mean success. Never retry the POST.
            existing = await ExistingAsync();
            if (existing == null) throw;
            return new Enrollment(existing, false);
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var customer = await _client.FindCustomerAsync(reference, ct);
        if (customer != null) ValidateCustomer(customer, reference);
        return customer;
    }

    private static void ValidateCustomer(Customer customer, string reference)
    {
        if (customer.Id <= 0 || customer.Reference != reference) throw InvalidResponse();
    }

    private async Task<IReadOnlyList<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var results = await _client.ListSubscriptionsAsync(customer.Id, ct);
        return results.Select(item => ToSubscription(item, customer)).OfType<Subscription>().ToArray();
    }

    private Subscription? ToSubscription(SubscriptionResponse response, Customer customer)
    {
        var subscription = response?.Subscription ?? throw InvalidResponse();
        if (subscription.Customer?.Id != customer.Id || subscription.Customer.Reference != customer.Reference)
            throw InvalidResponse();

        // Maxio also supports component-only subscriptions without a product.
        if (subscription.Product == null) return null;
        if (string.IsNullOrWhiteSpace(subscription.Product.ProductFamily?.Handle)) throw InvalidResponse();
        if (subscription.Product.ProductFamily.Handle != _family) return null;
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.Currency))
            throw InvalidResponse();

        // A grandfathered product version can differ from today's catalog price.
        var product = subscription.Product with { PriceInCents = subscription.ProductPriceInCents ?? subscription.Product.PriceInCents };
        return new Subscription(subscription.Id, ToPlan(product), subscription.Currency,
            subscription.State, subscription.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents == null || product.Interval is not > 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw InvalidResponse();

        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value,
            product.Interval.Value, product.IntervalUnit);
    }

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);
}
