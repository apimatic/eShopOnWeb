using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using static Microsoft.eShopWeb.Infrastructure.Maxio.MaxioClient;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bound lock storage independently of shopper count. Maxio references also identify
    // the same customer and enrollment across processes and after a lost response.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await client.GetProductsAsync(cancellationToken);
        var currency = await client.GetCurrencyAsync(cancellationToken);
        return products.Select(p => ToPlan(p, currency, p.PriceInCents)).ToList();
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var gate = Gates[(byte)StringComparer.Ordinal.GetHashCode(userId)];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await GetPlansAsync(cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle))
            {
                return null;
            }

            var customer = await EnsureCustomerAsync(userId, email, cancellationToken);
            var existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
            if (existing != null)
            {
                return new Enrollment(existing, false);
            }

            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}:{productHandle}"));
            try
            {
                var result = await client.CreateSubscriptionAsync(customer.Id, productHandle,
                    $"eshop-{Convert.ToHexString(key)}", cancellationToken);
                var subscription = ToSubscription(result, customer);
                if (subscription?.Plan.Handle != productHandle)
                {
                    throw new JsonException();
                }
                return new Enrollment(subscription, true);
            }
            catch (MaxioException ex) when (ex.IsConflict)
            {
                // A second server may have won the race. Only accept a verified match.
                existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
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

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId,
        CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ReadAsync(customer, cancellationToken);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer> EnsureCustomerAsync(string userId, string email, CancellationToken ct)
    {
        var reference = CustomerReference(userId);
        var customer = await client.FindCustomerAsync(reference, ct);
        if (customer != null)
        {
            return customer;
        }

        try
        {
            return await client.CreateCustomerAsync(reference, email, ct);
        }
        catch (MaxioException ex) when (ex.IsConflict)
        {
            customer = await client.FindCustomerAsync(reference, ct);
            if (customer == null)
            {
                throw;
            }
            return customer;
        }
    }

    private async Task<Subscription?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ReadAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<List<Subscription>> ReadAsync(Customer customer, CancellationToken ct)
    {
        var rows = await client.GetSubscriptionsAsync(customer.Id, ct);
        return rows.Select(row => ToSubscription(row, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? ToSubscription(SubscriptionResponse row, Customer customer)
    {
        var data = row?.Subscription ?? throw new JsonException();
        if (data.Customer != customer)
        {
            throw new JsonException();
        }
        if (data.Product == null || !client.InFamily(data.Product))
        {
            return null;
        }
        if (data.Id <= 0 || string.IsNullOrWhiteSpace(data.State))
        {
            throw new JsonException();
        }

        var plan = ToPlan(data.Product, data.Currency, data.ProductPriceInCents ?? data.Product.PriceInCents);
        return new Subscription(data.Id, plan, data.State, data.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(Product product, string? currency, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            string.IsNullOrWhiteSpace(currency) || price == null || product.Interval is not > 0 ||
            string.IsNullOrWhiteSpace(product.IntervalUnit))
        {
            throw new JsonException();
        }

        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency,
            product.Interval.Value, product.IntervalUnit);
    }
}
