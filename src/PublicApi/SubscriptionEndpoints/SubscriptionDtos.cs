using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansRequest : BaseRequest { }

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    internal string? UserName { get; set; }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    internal int SubscriptionId { get; set; }
    internal string? UserName { get; set; }
}

public class CancelSubscriptionRequest : BaseRequest
{
    internal int SubscriptionId { get; set; }
    internal string? UserName { get; set; }
}

public class MySubscriptionsRequest : BaseRequest
{
    internal string? UserName { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto? Subscription { get; set; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
