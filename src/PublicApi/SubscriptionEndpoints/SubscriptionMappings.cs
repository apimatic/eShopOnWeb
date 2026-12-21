using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio API models to the API's DTOs. Mapping is explicit (not AutoMapper)
/// because these are external-contract models from the Maxio OpenAPI specification.
/// </summary>
internal static class SubscriptionMappings
{
    public static SubscriptionPlanDto ToDto(MaxioProduct product)
    {
        return new SubscriptionPlanDto
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents / 100m,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit,
            TrialPriceInCents = product.TrialPriceInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable
        };
    }

    public static SubscriptionDto ToDto(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State,
            PlanHandle = product?.Handle,
            PlanName = product?.Name,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartedAt,
            NextBillingAt = subscription.CurrentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CanceledAt = subscription.CanceledAt,
            ExpiresAt = subscription.ExpiresAt
        };
    }
}