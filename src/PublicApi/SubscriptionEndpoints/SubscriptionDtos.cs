using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        Price = plan.Price,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
    };
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public decimal? Price { get; set; }
    public string State { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }

    public static SubscriptionDto From(SubscriptionDetails details) => new()
    {
        Id = details.Id,
        PlanHandle = details.PlanHandle,
        PlanName = details.PlanName,
        Price = details.Price,
        State = details.State,
        IsActive = details.IsActive,
        NextBillingDate = details.NextBillingAt,
        ActivatedAt = details.ActivatedAt,
        CanceledAt = details.CanceledAt,
        CreatedAt = details.CreatedAt,
    };
}

/// <summary>Response of every subscription write (subscribe / switch / cancel).</summary>
public class SubscriptionChangeResponse : BaseResponse
{
    public SubscriptionChangeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionChangeResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>True when nothing had to change because the subscription was already in the requested state (e.g. a repeated request).</summary>
    public bool AlreadyInRequestedState { get; set; }
}
