using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlansResponse : BaseResponse
{
    public SubscriptionPlansResponse() { }
    public SubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }

    public List<SubscriptionPlan> Plans { get; set; } = new();

    /// <summary>False when the listing was cut short by the page cap, so Plans may be partial.</summary>
    public bool IsComplete { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by GET /api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = string.Empty;
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse() { }
    public SubscribeResponse(Guid correlationId) : base(correlationId) { }

    public SubscriptionSummary? Subscription { get; set; }

    /// <summary>True when the user already had this subscription (idempotent replay).</summary>
    public bool AlreadySubscribed { get; set; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse() { }
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }

    public List<SubscriptionSummary> Subscriptions { get; set; } = new();
}
