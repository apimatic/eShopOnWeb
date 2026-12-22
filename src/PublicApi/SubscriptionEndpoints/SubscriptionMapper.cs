using System;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio wire objects to the API DTOs, and holds subscription-state rules shared
/// by the subscription endpoints.
/// </summary>
internal static class SubscriptionMapper
{
    public static SubscriptionDto ToDto(this MaxioSubscription subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State,
            ProductHandle = subscription.Product?.Handle,
            ProductName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents,
            Currency = subscription.Currency,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            CreatedAt = ParseDate(subscription.CreatedAt),
            ActivatedAt = ParseDate(subscription.ActivatedAt),
            CurrentPeriodStartsAt = ParseDate(subscription.CurrentPeriodStartedAt),
            CurrentPeriodEndsAt = ParseDate(subscription.CurrentPeriodEndsAt),
            NextBillingDate = ParseDate(subscription.NextAssessmentAt),
            CanceledAt = ParseDate(subscription.CanceledAt),
        };
    }

    /// <summary>
    /// A subscription counts as existing for idempotency purposes unless it has reached a
    /// terminal state (canceled or expired).
    /// </summary>
    public static bool IsLive(this MaxioSubscription subscription)
    {
        return !string.Equals(subscription.State, "canceled", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(subscription.State, "expired", StringComparison.OrdinalIgnoreCase);
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        return DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;
    }
}