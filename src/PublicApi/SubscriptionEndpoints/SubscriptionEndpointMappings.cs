using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio subscription service results to the API's DTOs.
/// </summary>
internal static class SubscriptionEndpointMappings
{
    public static SubscriptionPlanDto ToDto(this SubscriptionPlan plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        IsTaxable = plan.IsTaxable
    };

    public static UserSubscriptionDto ToDto(this UserSubscription subscription) => new()
    {
        SubscriptionId = subscription.SubscriptionId,
        State = subscription.State,
        Reference = subscription.Reference,
        CreatedAt = subscription.CreatedAt,
        NextBillingAt = subscription.NextBillingAt,
        Plan = subscription.Plan.ToDto()
    };

    public static List<SubscriptionPlanDto> ToDtoList(this IReadOnlyList<SubscriptionPlan> plans)
        => plans.Select(plan => plan.ToDto()).ToList();

    public static List<UserSubscriptionDto> ToDtoList(this IReadOnlyList<UserSubscription> subscriptions)
        => subscriptions.Select(subscription => subscription.ToDto()).ToList();
}