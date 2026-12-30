using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using static Microsoft.eShopWeb.Infrastructure.Billing.MaxioClient;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioSubscriptionBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bound memory even as new shoppers arrive. Maxio's site-unique references also
    // protect retries across hosts and after an interrupted POST.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken ct)
    {
        var products = await GetAvailableProductsAsync(ct);
        var currency = await client.GetCurrencyAsync(ct);
        return products.Select(p => Plan(p, p.PriceInCents, currency)).ToList();
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct)
    {
        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            var products = await GetAvailableProductsAsync(ct);
            if (!products.Any(p => p.Handle == productHandle))
            {
                return null;
            }

            var customer = await GetOrCreateCustomerAsync(userId, email, ct);
            var existing = await FindSubscriptionAsync(customer, productHandle, ct);
            if (existing != null)
            {
                return new Enrollment(existing, false);
            }

            // One enrollment per shopper and product. A changed catalog price must
            // not change the reference or trigger a second sale.
            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{customer.Reference}:{productHandle}"));
            try
            {
                var response = await client.CreateSubscriptionAsync(customer.Id, productHandle,
                    $"eshop-{Convert.ToHexString(key)}", ct);
                var result = ReadSubscription(response, customer);
                if (result?.Plan.Handle != productHandle)
                {
                    throw new MaxioException();
                }
                return new Enrollment(result, true);
            }
            catch (MaxioException e) when (IsPossibleDuplicate(e))
            {
                var winner = await FindSubscriptionAsync(customer, productHandle, ct);
                if (winner == null)
                {
                    throw;
                }
                return new Enrollment(winner, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var reference = CustomerReference(userId);
        var customer = await client.FindCustomerAsync(reference, ct);
        if (customer == null)
        {
            return Array.Empty<Subscription>();
        }

        return await ReadSubscriptionsAsync(Verify(customer, reference), ct);
    }

    private async Task<List<Product>> GetAvailableProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var entries = await client.GetProductsAsync(page, pageSize, ct);
            foreach (var entry in entries)
            {
                var product = entry?.Product ?? throw new MaxioException();
                if (product.ProductFamily?.Handle == client.Family && product.ProductFamily.ArchivedAt == null
                    && product.ArchivedAt == null && product.RequireCreditCard == false
                    && product.PriceInCents.HasValue && HasPlanDetails(product))
                {
                    products.Add(product);
                }
            }
            if (entries.Length < pageSize)
            {
                return products;
            }
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<Customer> GetOrCreateCustomerAsync(string userId, string email, CancellationToken ct)
    {
        var reference = CustomerReference(userId);
        var customer = await client.FindCustomerAsync(reference, ct);
        if (customer == null)
        {
            try
            {
                customer = await client.CreateCustomerAsync(reference, email, ct);
            }
            catch (MaxioException e) when (IsPossibleDuplicate(e))
            {
                customer = await client.FindCustomerAsync(reference, ct);
                if (customer == null)
                {
                    throw;
                }
            }
        }
        return Verify(customer, reference);
    }

    private static bool IsPossibleDuplicate(MaxioException e) =>
        e.Status is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity;

    private static Customer Verify(Customer customer, string reference) =>
        customer.Id > 0 && customer.Reference == reference ? customer : throw new MaxioException();

    private async Task<Subscription?> FindSubscriptionAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ReadSubscriptionsAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<List<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var entries = await client.GetSubscriptionsAsync(customer.Id, ct);
        return entries.Select(entry => ReadSubscription(entry, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? ReadSubscription(SubscriptionResponse response, Customer owner)
    {
        var item = response?.Subscription ?? throw new MaxioException();
        if (item.Customer?.Id != owner.Id || item.Customer.Reference != owner.Reference)
        {
            throw new MaxioException();
        }
        if (item.Product?.ProductFamily?.Handle != client.Family)
        {
            return null;
        }
        if (item.Id <= 0 || string.IsNullOrWhiteSpace(item.State))
        {
            throw new MaxioException();
        }
        // A subscriber may still pay the old price after a catalog price change.
        var plan = Plan(item.Product, item.ProductPriceInCents, item.Currency);
        return new Subscription(item.Id, plan, item.State, item.NextAssessmentAt);
    }

    private static bool HasPlanDetails(Product product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name)
        && product.Interval > 0 && !string.IsNullOrWhiteSpace(product.IntervalUnit);

    private static SubscriptionPlan Plan(Product product, long? cents, string? currency)
    {
        if (!HasPlanDetails(product) || cents == null || string.IsNullOrWhiteSpace(currency))
        {
            throw new MaxioException();
        }
        return new SubscriptionPlan(product.Handle!, product.Name!, cents.Value, currency, product.Interval, product.IntervalUnit!);
    }
}
