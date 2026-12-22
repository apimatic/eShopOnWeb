using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionDtoMapper
{
    public static SubscriptionPlanDto ToDto(this SubscriptionPlan plan) => new()
    {
        Id = plan.Id,
        Name = plan.Name,
        Handle = plan.Handle,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit
    };

    public static SubscriptionDto ToDto(this CustomerSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        Reference = subscription.Reference,
        PlanId = subscription.PlanId,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PriceInCents = subscription.PriceInCents,
        Currency = subscription.Currency,
        NextBillingDate = subscription.NextBillingDate,
        CurrentPeriodStart = subscription.CurrentPeriodStart,
        CurrentPeriodEnd = subscription.CurrentPeriodEnd,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt
    };

    public static IReadOnlyList<SubscriptionDto> ToDtoList(this IEnumerable<CustomerSubscription> subscriptions) =>
        subscriptions.Select(s => s.ToDto()).ToList();
}