using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (one of GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    /// <summary>Handle of the plan to move the subscription to.</summary>
    public string? PlanHandle { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<SubscriptionPlan> Plans { get; set; } = new();
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }
    public List<SubscriptionInfo> Subscriptions { get; set; } = new();
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionInfo? Subscription { get; set; }
}
