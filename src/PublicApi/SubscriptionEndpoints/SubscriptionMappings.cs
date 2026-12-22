using Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio models to the public API DTOs for the subscription endpoints.
/// </summary>
internal static class SubscriptionMappings
{
    public static SubscriptionPlanDto ToDto(this MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        TrialPriceInCents = product.TrialPriceInCents,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        RequiresCreditCard = product.RequireCreditCard
    };

    public static SubscriptionDto ToDto(this MaxioSubscription subscription)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State,
            PlanId = product?.Id ?? 0,
            PlanHandle = product?.Handle,
            PlanName = product?.Name,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndedAt = subscription.CurrentPeriodEndsAt,
            NextBillingAt = subscription.NextAssessmentAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
            CanceledAt = subscription.CanceledAt
        };
    }
}