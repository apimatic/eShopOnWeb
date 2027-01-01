using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlansResponse : BaseResponse
{
    public SubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionPlansResponse() { }

    public IReadOnlyList<SubscriptionPlan> Plans { get; set; } = Array.Empty<SubscriptionPlan>();

    /// <summary>True when the plan list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }

    public SubscriptionSummary? Subscription { get; set; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionsResponse() { }

    public IReadOnlyList<SubscriptionSummary> Subscriptions { get; set; } = Array.Empty<SubscriptionSummary>();

    /// <summary>True when the list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan (see GET /api/subscription-plans).</summary>
    public string PlanHandle { get; set; } = "";
}

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the new plan.</summary>
    public string PlanHandle { get; set; } = "";
}
