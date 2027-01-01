using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public sealed record ShopperSubscription(long Id, string? PlanHandle, string? PlanName, long? PriceInCents, string Currency,
    int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingAt);

public sealed record Enrollment(ShopperSubscription Subscription, bool Created);

public sealed class MaxioSubscriptionBilling
{
    private readonly MaxioClient _client;
    private readonly string? _familyHandle;

    internal MaxioSubscriptionBilling(MaxioClient client, string? familyHandle)
    {
        _client = client;
        _familyHandle = familyHandle;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _client.ListProductsAsync(cancellationToken);
        var site = await _client.ReadSiteAsync(cancellationToken);
        return products.Where(CanEnroll).Select(product => new SubscriptionPlan(product.Handle!, product.Name,
            product.Description, product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit)).ToArray();
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string name, string planHandle,
        CancellationToken cancellationToken)
    {
        var customerReference = Reference("customer", userId);
        var subscriptionReference = Reference("subscription", userId, _familyHandle, planHandle);
        var customer = await _client.FindCustomerAsync(customerReference, cancellationToken);
        if (customer is not null)
        {
            var existing = await _client.FindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                var confirmed = await ConfirmAsync(existing, subscriptionReference, customer.Id, cancellationToken);
                return new Enrollment(confirmed, Created: false);
            }
        }

        var products = await _client.ListProductsAsync(cancellationToken);
        if (!products.Any(product => CanEnroll(product) && product.Handle == planHandle))
        {
            return null;
        }

        var site = await _client.ReadSiteAsync(cancellationToken);
        var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        if (customer is null)
        {
            (customer, _) = await CreateOrRecoverAsync(
                () => _client.CreateCustomerAsync(customerReference, email, name, cancellationToken),
                () => _client.FindCustomerAsync(customerReference, cancellationToken), cancellationToken);
        }

        var (subscription, created) = await CreateOrRecoverAsync(
            () => _client.CreateSubscriptionAsync(customer.Id, planHandle, subscriptionReference, paymentCollectionMethod, cancellationToken),
            () => _client.FindSubscriptionAsync(subscriptionReference, cancellationToken), cancellationToken);
        var summary = await ConfirmAsync(subscription, subscriptionReference, customer.Id, cancellationToken);
        return new Enrollment(summary, created);
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerAsync(Reference("customer", userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<ShopperSubscription>();
        }

        var subscriptions = await _client.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(item => ToSummary(item.Subscription, customer.Id)).ToArray();
    }

    private static async Task<(T Value, bool Created)> CreateOrRecoverAsync<T>(Func<Task<T>> create,
        Func<Task<T?>> lookup, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return (await create(), true);
        }
        catch (MaxioBillingException ex) when (ex.UpstreamStatus is null or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity
            || (int)ex.UpstreamStatus >= 500)
        {
            // A conflicting write can be from another request whose result is still being committed.
            var attempts = ex.UpstreamStatus == HttpStatusCode.Conflict ? 4 : 1;
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
                }

                if (await lookup() is { } existing)
                {
                    return (existing, false);
                }
            }

            throw;
        }
    }

    private async Task<ShopperSubscription> ConfirmAsync(MaxioClient.Subscription subscription, string reference, long customerId,
        CancellationToken cancellationToken)
    {
        var summary = ToSummary(subscription, customerId);
        // A new record can become visible before Maxio has finished scheduling its first renewal.
        for (var attempt = 1; attempt <= 4 && IsSignupInProgress(summary); attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
            if (await _client.FindSubscriptionAsync(reference, cancellationToken) is { } refreshed)
            {
                summary = ToSummary(refreshed, customerId);
            }
        }

        return summary.State == "pending"
            ? throw new MaxioBillingException(HttpStatusCode.Conflict, TimeSpan.FromSeconds(1))
            : summary;
    }

    private static bool IsSignupInProgress(ShopperSubscription subscription) =>
        subscription.State == "pending" ||
        (subscription.State is "active" or "trialing" && subscription.NextBillingAt is null);

    private static bool CanEnroll(MaxioClient.Product product) =>
        !string.IsNullOrWhiteSpace(product.Handle) && product.ArchivedAt is null &&
        !product.RequireCreditCard && !product.RequireShippingAddress;

    private static string Reference(string purpose, params string?[] identity)
    {
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity));
        return $"eshop-{purpose}-{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static ShopperSubscription ToSummary(MaxioClient.Subscription subscription, long customerId)
    {
        if (subscription.Customer?.Id != customerId || subscription.Id <= 0 ||
            string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.Currency))
        {
            throw new MaxioBillingException();
        }

        return new ShopperSubscription(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.Product?.Interval,
            subscription.Product?.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }
}
