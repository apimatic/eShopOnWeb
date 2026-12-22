using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio wire models onto the public API DTOs.
/// </summary>
internal static class MaxioSubscriptionMapping
{
    public static SubscriptionPlanDto ToDto(this MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        TrialPrice = product.TrialPriceInCents.HasValue ? product.TrialPriceInCents.Value / 100m : null,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        Taxable = product.Taxable
    };

    public static SubscriptionDto ToDto(this MaxioSubscription subscription)
    {
        // Prefer the price actually subscribed to (product_price_in_cents); fall back to
        // the current plan price when Maxio has not populated it.
        var priceInCents = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : subscription.Product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State ?? string.Empty,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            Price = priceInCents / 100m,
            Interval = subscription.Product?.Interval ?? 0,
            IntervalUnit = subscription.Product?.IntervalUnit,
            Currency = subscription.Currency,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            TrialStartedAt = subscription.TrialStartedAt,
            TrialEndedAt = subscription.TrialEndedAt,
            ActivatedAt = subscription.ActivatedAt,
            ExpiresAt = subscription.ExpiresAt,
            CreatedAt = subscription.CreatedAt
        };
    }
}