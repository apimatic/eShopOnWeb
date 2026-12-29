using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string State { get; set; } = "";
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }

    public static SubscriptionDto From(SubscriptionInfo s) => new()
    {
        Id = s.Id, PlanHandle = s.PlanHandle, PlanName = s.PlanName, PriceInCents = s.PriceInCents, Price = s.Price,
        State = s.State, NextBillingDate = s.NextBillingAt, CurrentPeriodEndsAt = s.CurrentPeriodEndsAt, CanceledAt = s.CanceledAt,
    };
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan listing was cut short at the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string PlanHandle { get; set; } = "";
}

public class SwitchSubscriptionRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = "";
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
