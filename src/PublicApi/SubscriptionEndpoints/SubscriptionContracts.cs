using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list hit its safety cap and may be incomplete.</summary>
    public bool IsTruncated { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (one returned by GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to (one returned by GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Taken from the route; not read from the body.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int SubscriptionId { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }

    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
