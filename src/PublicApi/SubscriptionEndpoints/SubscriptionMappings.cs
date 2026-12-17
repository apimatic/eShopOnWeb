using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionMappings
{
    public static SubscriptionPlanDto ToDto(MaxioPlan plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.PriceInCents / 100m,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        RequireCreditCard = plan.RequireCreditCard
    };

    public static SubscriptionDto ToDto(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State,
        PlanHandle = subscription.ProductHandle ?? string.Empty,
        PlanName = subscription.ProductName ?? string.Empty,
        PriceInCents = subscription.PriceInCents ?? 0,
        Price = (subscription.PriceInCents ?? 0) / 100m,
        Interval = subscription.Interval,
        IntervalUnit = subscription.IntervalUnit,
        NextBillingDate = subscription.NextBillingDate,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod,
        Currency = subscription.Currency,
        CreatedAt = subscription.CreatedAt,
        CustomerId = subscription.CustomerId
    };
}
