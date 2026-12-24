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
    // Bound local contention without retaining locks for every shopper. Maxio's unique
    // references, not these locks, protect writes across processes and lost responses.
    private static readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await AvailableProductsAsync(cancellationToken);
        var currency = await client.GetCurrencyAsync(cancellationToken);
        return products.Select(p => ToPlan(p, currency, p.PriceInCents)).ToArray();
    }

    private async Task<List<Product>> AvailableProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var rows = await client.GetProductsAsync(page, pageSize, ct);
            foreach (var row in rows)
            {
                var product = row?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle == client.FamilyHandle && product.ArchivedAt == null &&
                    !product.RequireCreditCard && !product.RequireShippingAddress && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    products.Add(product);
                }
            }
            if (rows.Length < pageSize) return products;
        }
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = _gates[(uint)userId.GetHashCode() % _gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var products = await AvailableProductsAsync(cancellationToken);
            if (!products.Any(p => p.Handle == productHandle)) throw new BillingException(BillingFailure.PlanNotFound);

            var customer = await GetOrCreateCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var existing = await ListForCustomerAsync(customer, cancellationToken);
            var match = existing.FirstOrDefault(s => s.Plan.Handle == productHandle);
            if (match != null) return new Enrollment(match, false);

            // One enrollment per Identity user and plan, independent of catalog numeric IDs.
            var reference = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{customer.Reference}:{productHandle}")));
            try
            {
                var subscription = await client.CreateSubscriptionAsync(customer.Id, productHandle, reference, cancellationToken);
                if (subscription.Product?.Handle != productHandle || subscription.Product.ProductFamily?.Handle != client.FamilyHandle)
                    throw new BillingException(BillingFailure.InvalidResponse);
                return new Enrollment(ToDetails(subscription, customer), true);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // Another host may have won the reference race. Never assume every 422 means duplicate.
                var current = await ListForCustomerAsync(customer, cancellationToken);
                match = current.FirstOrDefault(s => s.Plan.Handle == productHandle);
                if (match == null) throw;
                return new Enrollment(match, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await client.FindCustomerAsync(reference, cancellationToken);
        if (customer == null) return Array.Empty<SubscriptionDetails>();
        return await ListForCustomerAsync(VerifyCustomer(customer, reference), cancellationToken);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer> GetOrCreateCustomerAsync(string reference, string email, CancellationToken ct)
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
                customer = await client.FindCustomerAsync(reference, ct);
                if (customer == null) throw;
            }
        }
        return VerifyCustomer(customer, reference);
    }

    private static Customer VerifyCustomer(Customer customer, string reference) =>
        customer.Id > 0 && customer.Reference == reference ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<List<SubscriptionDetails>> ListForCustomerAsync(Customer customer, CancellationToken ct)
    {
        var rows = await client.GetSubscriptionsAsync(customer.Id, ct);
        var details = new List<SubscriptionDetails>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            if (subscription.Product?.ProductFamily?.Handle == client.FamilyHandle)
                details.Add(ToDetails(subscription, customer));
        }
        return details;
    }

    private static SubscriptionDetails ToDetails(Subscription subscription, Customer customer)
    {
        if (subscription.Customer != customer || subscription.Id <= 0 || subscription.Product == null ||
            string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.PaymentCollectionMethod))
            throw new BillingException(BillingFailure.InvalidResponse);

        // A subscription can be grandfathered at a different price than today's catalog.
        var plan = ToPlan(subscription.Product, subscription.Currency, subscription.ProductPriceInCents);
        return new SubscriptionDetails(subscription.Id, plan, subscription.State,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt, subscription.PaymentCollectionMethod);
    }

    private static SubscriptionPlan ToPlan(Product product, string? currency, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            string.IsNullOrWhiteSpace(currency) || price == null || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingFailure.InvalidResponse);
        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency, product.Interval, product.IntervalUnit);
    }
}
