using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    /// <summary>True when the plan catalog was cut short by the page cap; the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

/// <summary>Request body of POST /api/subscriptions. The subscriber is never taken from the body.</summary>
public class SubscribeBody
{
    public string? PlanHandle { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string UserId { get; set; } = string.Empty;
    public string? PlanHandle { get; set; }
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(Guid correlationId) : base(correlationId) { }
    public SubscribeResponse() { }

    public SubscriptionDto? Subscription { get; set; }
}

public class MySubscriptionsRequest : BaseRequest
{
    public string UserId { get; set; } = string.Empty;
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionsResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
