using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by GET /api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = string.Empty;
}

public class SwitchPlanRequest : BaseRequest
{
    /// <summary>Handle of the new plan, one returned by GET /api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = string.Empty;
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<SubscriptionPlan> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short at the page ceiling.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionSummary? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }
    public List<SubscriptionSummary> Subscriptions { get; set; } = new();
    /// <summary>True when the list was cut short at the page ceiling.</summary>
    public bool Truncated { get; set; }
}
