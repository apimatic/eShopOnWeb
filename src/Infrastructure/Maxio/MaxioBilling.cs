using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling : ISubscriptionBilling
{
    // Bound the lock pool independently of shopper count. Serialize customer creation
    // across different plans for the same shopper, including concurrent first clicks.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly MaxioClient _client;

    public MaxioBilling(MaxioClient client)
    {
        _client = client;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _client.ListProductsAsync(cancellationToken);
        var site = await _client.GetSiteAsync(cancellationToken);
        return products.Where(IsAvailable).Select(p => ToPlan(p, site.Currency)).ToList();
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        if (customer == null)
            return Array.Empty<Subscription>();

        var subscriptions = await _client.ListSubscriptionsAsync(customer, cancellationToken);
        return subscriptions.Where(s => s.Product?.ProductFamily?.Handle == _client.Family)
            .Select(ToSubscription).ToList();
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var products = await _client.ListProductsAsync(cancellationToken);
            var product = products.FirstOrDefault(p => p.Handle == productHandle && IsAvailable(p));
            if (product == null)
                return null;

            var site = await _client.GetSiteAsync(cancellationToken);
            // Validate the price and cadence before writing any billing records.
            var plan = ToPlan(product, site.Currency);
            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var subscriptions = await _client.ListSubscriptionsAsync(customer, cancellationToken);
            var matches = subscriptions.Where(s => Matches(s, productHandle)).ToList();
            var existing = matches.FirstOrDefault(IsCurrent);
            if (existing != null)
                return new Enrollment(ToSubscription(existing), false);

            // Reuse the reference on retries, including a lost POST response. Only
            // a terminal subscription permits a fresh enrollment for this plan.
            var previousId = matches.Select(s => s.Id).DefaultIfEmpty().Max();
            var reference = $"{customer.Reference}-{plan.Handle}-{previousId}";
            try
            {
                var created = await _client.CreateSubscriptionAsync(customer, plan.Handle, reference,
                    site.RelationshipInvoicingEnabled ? "remittance" : "invoice", cancellationToken);
                if (!Matches(created, productHandle))
                    throw MaxioClient.InvalidResponse();

                return new Enrollment(ToSubscription(created), true);
            }
            catch (MaxioException ex) when (ex.Failure == MaxioFailure.Rejected)
            {
                // Another instance may have won the same reference.
                var current = await _client.ListSubscriptionsAsync(customer, cancellationToken);
                var winner = current.FirstOrDefault(s => Matches(s, productHandle) && IsCurrent(s));
                if (winner == null)
                    throw;
                return new Enrollment(ToSubscription(winner), false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await _client.FindCustomerAsync(reference, ct);
        if (customer != null)
            return customer;

        try
        {
            return await _client.CreateCustomerAsync(reference, email, ct);
        }
        catch (MaxioException ex) when (ex.Failure == MaxioFailure.Rejected)
        {
            customer = await _client.FindCustomerAsync(reference, ct);
            if (customer == null)
                throw;
            return customer;
        }
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private bool IsAvailable(Product product) =>
        product.ProductFamily?.Handle == _client.Family && product.ProductFamily.ArchivedAt == null &&
        product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle);

    private bool Matches(MaxioSubscription subscription, string handle) =>
        subscription.Product?.ProductFamily?.Handle == _client.Family && subscription.Product.Handle == handle;

    private static bool IsCurrent(MaxioSubscription subscription) =>
        subscription.State is not ("canceled" or "expired" or "failed_to_create");

    private static Subscription ToSubscription(MaxioSubscription subscription) =>
        new(subscription.Id, ToPlan(subscription.Product ?? throw MaxioClient.InvalidResponse(),
            subscription.Currency, subscription.ProductPriceInCents),
            subscription.State, subscription.NextAssessmentAt);

    private static SubscriptionPlan ToPlan(Product product, string currency, long? subscribedPrice = null)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            string.IsNullOrWhiteSpace(currency) || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw MaxioClient.InvalidResponse();

        return new SubscriptionPlan(product.Handle, product.Name,
            subscribedPrice ?? product.PriceInCents ?? throw MaxioClient.InvalidResponse(),
            currency, product.Interval, product.IntervalUnit);
    }
}
