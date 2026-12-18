using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionDtoMapper
{
    public static SubscriptionPlanDto ToDto(SubscriptionPlan plan)
    {
        return new SubscriptionPlanDto
        {
            Id = plan.Id,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = plan.PriceInCents / 100m,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            InitialChargeInCents = plan.InitialChargeInCents,
            TrialPriceInCents = plan.TrialPriceInCents,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            Taxable = plan.Taxable,
            RequiresPaymentMethod = plan.RequiresPaymentMethod
        };
    }

    public static SubscriptionDto ToDto(BillingSubscription subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            CustomerId = subscription.CustomerId,
            CustomerReference = subscription.CustomerReference,
            Reference = subscription.Reference,
            ProductId = subscription.ProductId,
            PlanHandle = subscription.ProductHandle ?? string.Empty,
            PlanName = subscription.ProductName ?? string.Empty,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.PriceInCents / 100m,
            State = subscription.State,
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CreatedAt = subscription.CreatedAt
        };
    }
}
