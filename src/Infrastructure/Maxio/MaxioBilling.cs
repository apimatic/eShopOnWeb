using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling(MaxioClient client, IOptions<MaxioOptions> options, MaxioRequestLimits limits) : ISubscriptionBilling
{
    private readonly string _family = options.Value.ProductFamilyHandle!;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await client.ListProductsAsync(cancellationToken);
        return products.Where(p => p.ProductFamily?.Handle == _family && p.ProductFamily.ArchivedAt == null && p.ArchivedAt == null &&
                !p.RequireCreditCard && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => ToPlan(p, p.PriceInCents)).ToList();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(userId, cancellationToken);
        return customer == null ? [] : await ReadSubscriptionsAsync(userId, customer, cancellationToken);
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = limits.SignupFor(userId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            if (!plans.Any(p => p.Handle == productHandle)) return null;

            var customer = await client.FindCustomerAsync(userId, cancellationToken)
                ?? await CreateCustomerAsync(userId, email, cancellationToken);
            var existing = await ReadSubscriptionsAsync(userId, customer, cancellationToken);
            var match = existing.FirstOrDefault(s => s.Plan.Handle == productHandle);
            if (match != null) return new Enrollment(match, false);

            var token = Token($"subscription:{userId}:{_family}:{productHandle}");
            try
            {
                var result = await client.CreateSubscriptionAsync(customer.Id, productHandle, token, cancellationToken);
                var subscription = ToSubscription(result.Subscription, customer);
                if (subscription?.Plan.Handle != productHandle) throw new MaxioException(MaxioFailure.InvalidResponse);
                return new Enrollment(subscription, true);
            }
            catch (MaxioException ex) when (CanReconcile(ex))
            {
                // Never repeat an ambiguous write. Look for a committed subscription owned by this shopper.
                var current = await ReadSubscriptionsAsync(userId, customer, cancellationToken);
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

    private async Task<Customer> CreateCustomerAsync(string userId, string email, CancellationToken ct)
    {
        try
        {
            return await client.CreateCustomerAsync(userId, email, Token($"customer:{userId}"), ct);
        }
        catch (MaxioException ex) when (CanReconcile(ex))
        {
            var customer = await client.FindCustomerAsync(userId, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    private async Task<List<ShopperSubscription>> ReadSubscriptionsAsync(string userId, Customer customer, CancellationToken ct)
    {
        if (customer.Id <= 0 || customer.Reference != userId) throw new MaxioException(MaxioFailure.InvalidResponse);
        var rows = await client.ListSubscriptionsAsync(customer.Id, ct);
        var subscriptions = new List<ShopperSubscription>();
        foreach (var row in rows)
        {
            var subscription = ToSubscription(row?.Subscription, customer);
            if (subscription != null) subscriptions.Add(subscription);
        }
        return subscriptions;
    }

    private ShopperSubscription? ToSubscription(Subscription? subscription, Customer customer)
    {
        if (subscription == null || subscription.Id <= 0 || subscription.Customer != customer ||
            string.IsNullOrWhiteSpace(subscription.State)) throw new MaxioException(MaxioFailure.InvalidResponse);
        var product = subscription.Product;
        if (product == null) return null; // Component-only subscriptions are not plans.
        if (string.IsNullOrWhiteSpace(product.ProductFamily?.Handle)) throw new MaxioException(MaxioFailure.InvalidResponse);
        if (product.ProductFamily.Handle != _family) return null;
        var plan = ToPlan(product, subscription.ProductPriceInCents ?? product.PriceInCents);
        var nextBilling = subscription.State is "canceled" or "expired" or "failed_to_create" or "on_hold"
            ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;
        return new ShopperSubscription(subscription.Id, plan, subscription.State, nextBilling, subscription.Currency);
    }

    private static SubscriptionPlan ToPlan(Product product, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price is null or < 0 || product.Interval < 1 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new MaxioException(MaxioFailure.InvalidResponse);
        return new SubscriptionPlan(product.Handle, product.Name, price.Value, product.Interval, product.IntervalUnit);
    }

    private static bool CanReconcile(MaxioException ex) => ex.Failure is MaxioFailure.Conflict or MaxioFailure.Rejected
        or MaxioFailure.Timeout or MaxioFailure.Unavailable;

    // Same logical operation on different hosts/retries must send the same Maxio uniqueness_token.
    private static string Token(string operation) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(operation)).AsSpan(0, 16)).ToString();
}
