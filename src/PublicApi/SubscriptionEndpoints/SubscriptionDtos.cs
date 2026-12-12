using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    /// <summary>Price in major currency units (PriceInCents / 100).</summary>
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.PriceInCents / 100m,
        Currency = plan.Currency,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
    };
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    /// <summary>Price in major currency units (PriceInCents / 100).</summary>
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    /// <summary>Billing-system state, e.g. "active".</summary>
    public string? State { get; set; }
    /// <summary>End of the current period: when the next regular charge is scheduled (keeps the billing site's UTC offset).</summary>
    public DateTimeOffset? NextBillingAt { get; set; }
    /// <summary>When the next charge will actually be attempted (differs from NextBillingAt during renewal retries).</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }

    public static SubscriptionDto From(CustomerSubscription s) => new()
    {
        Id = s.Id,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        PriceInCents = s.PriceInCents,
        Price = s.PriceInCents / 100m,
        Currency = s.Currency,
        State = s.State,
        NextBillingAt = s.NextBillingAt,
        NextAssessmentAt = s.NextAssessmentAt,
        CurrentPeriodStartedAt = s.CurrentPeriodStartedAt,
        CreatedAt = s.CreatedAt,
    };
}

/// <summary>Body of every billing failure response.</summary>
public class BillingErrorResponse
{
    public int StatusCode { get; set; }
    public string Message { get; set; } = string.Empty;
    /// <summary>Reasons given by the billing system when it rejected the request (422).</summary>
    public IReadOnlyList<string> Errors { get; set; } = Array.Empty<string>();
    /// <summary>On 409: the live subscription the shopper already holds.</summary>
    public SubscriptionDto? ExistingSubscription { get; set; }
}
