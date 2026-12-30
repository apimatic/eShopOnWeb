using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListSubscriptionsResponse : BaseResponse
{
    public ListSubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (as listed by GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Taken from the route.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int SubscriptionId { get; set; }

    /// <summary>Handle of the plan to move to.</summary>
    public string? PlanHandle { get; set; }
}
