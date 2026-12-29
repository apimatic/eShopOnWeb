using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlansResponse : BaseResponse
{
    public SubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionPlansResponse() { }

    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>False when the plan list was cut short at a page cap.</summary>
    public bool IsComplete { get; set; } = true;
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }

    public SubscriptionDto Subscription { get; set; } = new();
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionsResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public class PlanHandleRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SubscriptionIdRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
}
