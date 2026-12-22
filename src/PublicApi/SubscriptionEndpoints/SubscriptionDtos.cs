using System;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan (recurring product) available for purchase, as exposed by Maxio.
/// </summary>
public class SubscriptionPlanDto
{
    public long Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool RequireCreditCard { get; set; }
    public bool Taxable { get; set; }
}

/// <summary>
/// A customer's subscription, as recorded in Maxio.
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    /// <summary>Maxio subscription state, e.g. "active", "trialing", "past_due", "canceled".</summary>
    public string? State { get; set; }
    public SubscriptionPlanDto? Plan { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public bool CancelAtEndOfPeriod { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    /// <summary>Next billing (assessment) date, from Maxio's next_assessment_at.</summary>
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

/// <summary>
/// Maps Maxio wire models to the public API DTOs.
/// </summary>
public static class MaxioSubscriptionMapper
{
    public static SubscriptionPlanDto MapPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        RequireCreditCard = product.RequireCreditCard,
        Taxable = product.Taxable
    };

    public static SubscriptionDto MapSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State,
        Plan = subscription.Product is not null ? MapPlan(subscription.Product) : null,
        Price = subscription.ProductPriceInCents / 100m,
        Currency = subscription.Currency,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
        ActivatedAt = subscription.ActivatedAt,
        CreatedAt = subscription.CreatedAt,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        CanceledAt = subscription.CanceledAt
    };
}