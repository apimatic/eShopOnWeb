using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansRequest : BaseRequest { }

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<PlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}

public class SubscribeBody
{
    /// <summary>Plan to subscribe to; defaults to Maxio:DefaultPlanHandle when omitted.</summary>
    public string? PlanHandle { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; init; }
}

public class SwitchPlanBody
{
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
}

public class CancelSubscriptionRequest : BaseRequest
{
    public int SubscriptionId { get; init; }
}

public class ListMySubscriptionsRequest : BaseRequest { }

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
