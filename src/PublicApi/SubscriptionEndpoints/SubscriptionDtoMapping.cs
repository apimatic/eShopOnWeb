using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps the ApplicationCore subscription projections onto the PublicApi DTOs
/// (the repo maps endpoint DTOs by hand, as CatalogItemGetByIdEndpoint does).
/// </summary>
internal static class SubscriptionDtoMapping
{
    public static SubscriptionPlanDto ToDto(SubscriptionPlanInfo plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        TrialPriceInCents = plan.TrialPriceInCents,
        RequireCreditCard = plan.RequireCreditCard,
        Taxable = plan.Taxable
    };

    public static SubscriptionDto ToDto(UserSubscriptionInfo subscription) => new()
    {
        Reference = subscription.Reference,
        SubscriptionId = subscription.SubscriptionId,
        State = subscription.State,
        ProductHandle = subscription.ProductHandle,
        ProductName = subscription.ProductName,
        ProductPriceInCents = subscription.ProductPriceInCents,
        CurrentBillingAmountInCents = subscription.CurrentBillingAmountInCents,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        NextBillingDate = subscription.NextBillingDate,
        ActivatedAt = subscription.ActivatedAt
    };

    public static List<SubscriptionPlanDto> ToPlanDtoList(IReadOnlyList<SubscriptionPlanInfo> plans) =>
        plans.Select(ToDto).ToList();

    public static List<SubscriptionDto> ToSubscriptionDtoList(IReadOnlyList<UserSubscriptionInfo> subscriptions) =>
        subscriptions.Select(ToDto).ToList();
}