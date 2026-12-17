using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionDtoMapper
{
    public static SubscriptionDto MapSubscription(SubscriptionInfo subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            CustomerId = subscription.CustomerId,
            CustomerReference = subscription.CustomerReference,
            PlanId = subscription.PlanId,
            PlanHandle = subscription.PlanHandle,
            ProductHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            State = subscription.State,
            NextBillingDate = subscription.NextBillingDate,
            NextAssessmentAt = subscription.NextBillingDate,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            Reference = subscription.Reference,
            Currency = subscription.Currency,
            BalanceInCents = subscription.BalanceInCents,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }
}
