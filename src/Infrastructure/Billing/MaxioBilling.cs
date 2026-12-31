using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using static Microsoft.eShopWeb.Infrastructure.Billing.MaxioClient;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bound memory independently of account count. Maxio references protect across processes.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var currency = (await client.SiteAsync(cancellationToken)).Site?.Currency;
        if (string.IsNullOrWhiteSpace(currency))
            throw new MaxioException(BillingFailure.InvalidResponse);

        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var results = await client.ProductsAsync(page, pageSize, cancellationToken);
            foreach (var item in results)
            {
                var product = item?.Product ?? throw new MaxioException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle != client.Family || product.ArchivedAt != null ||
                    product.RequireCreditCard || string.IsNullOrWhiteSpace(product.Handle))
                    continue;

                plans.Add(ToPlan(product, product.PriceInCents, currency));
            }

            if (results.Length < pageSize)
                return plans;
        }
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle))
                return null;

            var reference = CustomerReference(userId);
            var customer = await EnsureCustomerAsync(reference, email, cancellationToken);
            var existing = await FindSubscriptionAsync(customer, productHandle, cancellationToken);
            if (existing != null)
                return new Enrollment(existing, false);

            // Same reference on every attempt, including after an ambiguous network failure.
            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{reference}/{productHandle}"));
            try
            {
                var result = await client.CreateSubscriptionAsync(customer.Id, productHandle,
                    "eshop-" + Convert.ToHexString(key), cancellationToken);
                var created = ToSubscription(result, customer);
                if (created?.Plan.Handle != productHandle)
                    throw new MaxioException(BillingFailure.InvalidResponse);

                return new Enrollment(created, true);
            }
            catch (MaxioException e) when (e.Failure == BillingFailure.Rejected)
            {
                // A concurrent instance may have already committed this reference.
                existing = await FindSubscriptionAsync(customer, productHandle, cancellationToken);
                if (existing == null) throw;
                return new Enrollment(existing, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var existing = await client.FindCustomerAsync(reference, ct);
        if (existing != null) return existing;

        try
        {
            return await client.CreateCustomerAsync(reference, email, ct);
        }
        catch (MaxioException e) when (e.Failure == BillingFailure.Rejected)
        {
            var customer = await client.FindCustomerAsync(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    private async Task<Subscription?> FindSubscriptionAsync(Customer customer, string handle, CancellationToken ct)
    {
        var subscriptions = await ListForCustomerAsync(customer, ct);
        return subscriptions.FirstOrDefault(s => s.Plan.Handle == handle);
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? [] : await ListForCustomerAsync(customer, cancellationToken);
    }

    private async Task<List<Subscription>> ListForCustomerAsync(Customer customer, CancellationToken ct)
    {
        var results = await client.SubscriptionsAsync(customer.Id, ct);
        return results.Select(r => ToSubscription(r, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? ToSubscription(SubscriptionResponse? response, Customer customer)
    {
        var data = response?.Subscription;
        if (data is not { Id: > 0 } || data.Customer?.Id != customer.Id ||
            data.Customer.Reference != customer.Reference || string.IsNullOrWhiteSpace(data.State))
            throw new MaxioException(BillingFailure.InvalidResponse);

        // A customer may also have planless subscriptions or products in other families.
        if (data.Product == null)
            return null;
        if (string.IsNullOrWhiteSpace(data.Product.ProductFamily?.Handle))
            throw new MaxioException(BillingFailure.InvalidResponse);
        if (data.Product.ProductFamily.Handle != client.Family)
            return null;

        var plan = ToPlan(data.Product, data.ProductPriceInCents ?? data.Product.PriceInCents, data.Currency);
        var nextBilling = data.NextAssessmentAt ?? (data.State == "active" ? data.CurrentPeriodEndsAt : null);
        return new Subscription(data.Id, plan, data.State, nextBilling);
    }

    private static SubscriptionPlan ToPlan(Product product, long? price, string? currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price is null or < 0 || string.IsNullOrWhiteSpace(currency) || product.Interval <= 0 ||
            string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new MaxioException(BillingFailure.InvalidResponse);

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency,
            product.Interval, product.IntervalUnit);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";
}
