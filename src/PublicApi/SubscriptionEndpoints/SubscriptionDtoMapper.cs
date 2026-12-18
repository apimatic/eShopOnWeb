using System.Globalization;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionDtoMapper
{
    public static SubscriptionPlanDto MapPlan(SubscriptionPlan plan)
    {
        return new SubscriptionPlanDto
        {
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = FormatPrice(plan.PriceInCents),
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            InitialChargeInCents = plan.InitialChargeInCents,
            RequireCreditCard = plan.RequireCreditCard,
            Taxable = plan.Taxable,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            TrialPriceInCents = plan.TrialPriceInCents,
            ProductPricePointId = plan.ProductPricePointId,
            ProductPricePointHandle = plan.ProductPricePointHandle
        };
    }

    public static SubscriptionDto Map(SubscriptionInfo subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            CustomerId = subscription.CustomerId,
            CustomerReference = subscription.CustomerReference,
            Reference = subscription.Reference,
            State = subscription.State,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            Price = FormatPrice(subscription.PriceInCents),
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            NextBillingDate = subscription.NextBillingDate,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            CanceledAt = subscription.CanceledAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }

    private static string FormatPrice(long priceInCents)
    {
        return (priceInCents / 100m).ToString("0.00", CultureInfo.InvariantCulture);
    }
}
