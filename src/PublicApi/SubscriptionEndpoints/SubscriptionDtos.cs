using System;
using System.Collections.Generic;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string PlanHandle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public long? PriceInCents { get; set; }

    public decimal? Price { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public string? PricePointHandle { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlanInfo plan)
    {
        return new SubscriptionPlanDto
        {
            PlanHandle = plan.PlanHandle,
            Name = plan.Name,
            PriceInCents = plan.PriceInCents,
            Price = plan.Price,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            PricePointHandle = plan.PricePointHandle
        };
    }
}

public class SubscriptionDto
{
    public int? Id { get; set; }

    public string? Reference { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    public long? PriceInCents { get; set; }

    public decimal? Price { get; set; }

    public string? State { get; set; }

    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public int? ProductPricePointId { get; set; }

    public string? ProductPricePointType { get; set; }

    public static SubscriptionDto From(SubscriptionInfo subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            State = subscription.State,
            NextBillingDate = subscription.NextBillingDate,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            ProductPricePointId = subscription.ProductPricePointId,
            ProductPricePointType = subscription.ProductPricePointType
        };
    }
}

internal static class SubscriptionIdentity
{
    public static string? GetUserName(ClaimsPrincipal user)
    {
        return user.Identity?.Name
               ?? user.FindFirst(ClaimTypes.Name)?.Value
               ?? user.FindFirst("unique_name")?.Value
               ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    }
}
