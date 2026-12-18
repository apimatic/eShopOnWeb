using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionDtoMapper
{
    public static SubscriptionPlanDto Map(SubscriptionPlan plan)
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
            TrialPriceInCents = plan.TrialPriceInCents,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            RequireCreditCard = plan.RequireCreditCard,
            Taxable = plan.Taxable,
            IsDefault = plan.IsDefault,
            ProductPricePointName = plan.ProductPricePointName
        };
    }

    public static SubscriptionDetailsDto Map(SubscriptionDetails details)
    {
        return new SubscriptionDetailsDto
        {
            Id = details.Id,
            CustomerId = details.CustomerId,
            Reference = details.Reference,
            Plan = details.PlanName,
            PlanName = details.PlanName,
            PlanHandle = details.PlanHandle,
            PriceInCents = details.PriceInCents,
            Price = details.PriceInCents / 100m,
            State = details.State,
            NextBillingDate = details.NextBillingDate,
            CurrentPeriodEndsAt = details.CurrentPeriodEndsAt,
            ActivatedAt = details.ActivatedAt,
            CreatedAt = details.CreatedAt,
            PaymentCollectionMethod = details.PaymentCollectionMethod,
            AlreadySubscribed = details.AlreadySubscribed
        };
    }
}
