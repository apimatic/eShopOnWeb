using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto Subscription { get; set; } = new();
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    /// <summary>True when the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    [Microsoft.AspNetCore.Mvc.FromRoute(Name = "subscriptionId")] public int SubscriptionId { get; set; }
    [Microsoft.AspNetCore.Mvc.FromBody] public SwitchPlanBody Body { get; set; } = new();
}

public class SwitchPlanBody
{
    public string PlanHandle { get; set; } = string.Empty;
}

public class CancelSubscriptionRequest : BaseRequest
{
    [Microsoft.AspNetCore.Mvc.FromRoute(Name = "subscriptionId")] public int SubscriptionId { get; set; }
}
