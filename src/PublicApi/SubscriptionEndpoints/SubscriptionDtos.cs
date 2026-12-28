using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to, as returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to move the subscription to.</summary>
    public string? PlanHandle { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<PlanView> Plans { get; set; } = new();
    /// <summary>True when the plan catalogue was cut short by the page cap.</summary>
    public bool IsTruncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId, SubscriptionView subscription) : base(correlationId)
    {
        Subscription = subscription;
    }
    public SubscriptionView Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionView> Subscriptions { get; set; } = new();
    /// <summary>True when the subscription list was cut short by the page cap.</summary>
    public bool IsTruncated { get; set; }
}
