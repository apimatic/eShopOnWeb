using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionService(MaxioClient maxio)
{
    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = (await maxio.GetProductsAsync(cancellationToken)).Where(CanSubscribe).ToArray();
        if (products.Length == 0)
        {
            return Array.Empty<SubscriptionPlanDto>();
        }

        var site = await maxio.GetSiteAsync(cancellationToken);
        return products.Select(p => new SubscriptionPlanDto(p.Handle!, p.Name, p.Description, p.PriceInCents,
            site.Currency, p.Interval, p.IntervalUnit)).ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        VerifyCustomer(customer, reference);
        var subscriptions = await maxio.GetSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(ToDto).ToArray();
    }

    public async Task<(SubscriptionDto Subscription, bool Created)?> SubscribeAsync(
        string userId, string email, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(userId);
        var subscriptionReference = CreateReference("subscription", $"{customerReference}:{planHandle}");
        var existing = await maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return (await ConfirmSubscriptionAsync(existing, subscriptionReference, customerReference, cancellationToken), false);
        }

        var products = await maxio.GetProductsAsync(cancellationToken);
        if (!products.Any(p => p.Handle == planHandle && CanSubscribe(p)))
        {
            return null;
        }

        var site = await maxio.GetSiteAsync(cancellationToken);
        var customer = await maxio.FindCustomerAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            var signup = await WriteAndReconcileAsync(
                () => maxio.CreateCustomerAsync(customerReference, email, cancellationToken),
                () => maxio.FindCustomerAsync(customerReference, cancellationToken),
                cancellationToken);
            customer = signup.Value;
        }

        VerifyCustomer(customer, customerReference);
        var enrollment = await WriteAndReconcileAsync(
            () => maxio.CreateSubscriptionAsync(subscriptionReference, planHandle, customer.Id, site, cancellationToken),
            () => maxio.FindSubscriptionAsync(subscriptionReference, cancellationToken),
            cancellationToken);
        var subscription = await ConfirmSubscriptionAsync(enrollment.Value, subscriptionReference, customerReference, cancellationToken);
        return (subscription, enrollment.Created);
    }

    private async Task<SubscriptionDto> ConfirmSubscriptionAsync(MaxioSubscription subscription, string reference,
        string customerReference, CancellationToken cancellationToken)
    {
        var result = VerifySubscription(subscription, reference, customerReference);
        // Concurrent lookup can see a pending subscription before Maxio finishes signup.
        for (var attempt = 1; result.State == "pending" && attempt <= 4; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), cancellationToken);
            subscription = await maxio.ReadSubscriptionAsync(result.Id, cancellationToken);
            result = VerifySubscription(subscription, reference, customerReference);
        }

        return result;
    }

    private static async Task<(T Value, bool Created)> WriteAndReconcileAsync<T>(
        Func<Task<T>> write, Func<Task<T?>> lookup, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return (await write(), true);
        }
        catch (MaxioException error) when (error.Status is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout || (int)error.Status >= 500)
        {
            // A write may have succeeded even when its response failed or another request won the race.
            var attempts = error.Status == HttpStatusCode.UnprocessableEntity ? 1 : 3;
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                var existing = await lookup();
                if (existing is not null)
                {
                    return (existing, false);
                }

                if (attempt + 1 < attempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(350 * (attempt + 1)), cancellationToken);
                }
            }

            throw;
        }
    }

    private static bool CanSubscribe(MaxioProduct product) => !string.IsNullOrWhiteSpace(product.Handle)
        && product.ArchivedAt is null && !product.RequireCreditCard
        && !product.RequireBillingAddress && !product.RequireShippingAddress;

    private static string CustomerReference(string userId) => CreateReference("customer", userId);

    private static string CreateReference(string type, string identity)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        return $"eshop-{type}-{hash}";
    }

    private static void VerifyCustomer(MaxioCustomer customer, string reference)
    {
        if (customer.Id <= 0 || customer.Reference != reference)
        {
            throw new MaxioException(HttpStatusCode.BadGateway, "verify customer");
        }
    }

    private static SubscriptionDto VerifySubscription(MaxioSubscription subscription, string reference, string customerReference)
    {
        if (subscription.Id <= 0 || subscription.Reference != reference || subscription.Customer?.Reference != customerReference)
        {
            throw new MaxioException(HttpStatusCode.BadGateway, "verify subscription");
        }

        return ToDto(subscription);
    }

    private static SubscriptionDto ToDto(MaxioSubscription subscription) =>
        new(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents,
            subscription.Currency, subscription.Product?.Interval, subscription.Product?.IntervalUnit,
            subscription.State, subscription.NextAssessmentAt);
}

public sealed record SubscriptionPlanDto(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(long Id, string? PlanHandle, string? PlanName, long? PriceInCents, string Currency,
    int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingAt);
