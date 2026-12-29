using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan p) => new()
    {
        Handle = p.Handle, Name = p.Name, Description = p.Description,
        PriceInCents = p.PriceInCents, Interval = p.Interval, IntervalUnit = p.IntervalUnit
    };
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string State { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }

    public static SubscriptionDto From(SubscriptionInfo s) => new()
    {
        SubscriptionId = s.SubscriptionId, State = s.State, IsActive = s.IsActive, PlanHandle = s.PlanHandle,
        PlanName = s.PlanName, PriceInCents = s.PriceInCents, NextBillingDate = s.NextBillingDate, CanceledAt = s.CanceledAt
    };
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>False when the plan list was cut short at its page cap.</summary>
    public bool IsComplete { get; set; }
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to.</summary>
    public string PlanHandle { get; set; } = string.Empty;
}

public class SwitchSubscriptionRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
    /// <summary>Handle of the plan to move to.</summary>
    public string PlanHandle { get; set; } = string.Empty;
}

public class CancelSubscriptionRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
