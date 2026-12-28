using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string? State { get; set; }
    public bool IsActive => string.Equals(State, "active", StringComparison.Ordinal);
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>True when the page cap was hit: the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    /// <summary>True when the page cap was hit: the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDetailResponse : BaseResponse
{
    public SubscriptionDetailResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to. Defaults to nothing: it must be a plan from GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
    [JsonIgnore] public string UserName { get; set; } = "";
}

public class SwitchSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    [JsonIgnore] public int SubscriptionId { get; set; }
    [JsonIgnore] public string UserName { get; set; } = "";
}

public class CancelMySubscriptionRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
    public string UserName { get; set; } = "";
}
