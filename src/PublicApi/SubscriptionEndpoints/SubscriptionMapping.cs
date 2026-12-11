using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionMapping
{
    public static SubscriptionPlanDto ToDto(this BillingPlan plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.PriceInCents / 100m,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
    };

    public static SubscriptionDto ToDto(this BillingSubscription s) => new()
    {
        Id = s.Id,
        Reference = s.Reference,
        State = s.State,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        PriceInCents = s.PriceInCents,
        Price = s.PriceInCents / 100m,
        Currency = s.Currency,
        PaymentCollectionMethod = s.PaymentCollectionMethod,
        Interval = s.Interval,
        IntervalUnit = s.IntervalUnit,
        CurrentPeriodStartedAt = s.CurrentPeriodStartedAt,
        NextBillingAt = s.CurrentPeriodEndsAt ?? s.NextAssessmentAt,
        NextAssessmentAt = s.NextAssessmentAt,
        CreatedAt = s.CreatedAt,
    };
}
