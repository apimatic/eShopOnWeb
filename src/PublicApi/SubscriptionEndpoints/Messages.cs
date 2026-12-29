using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansRequest : BaseRequest { }

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    public bool IsComplete { get; set; } = true;
}

public class SubscribeApiRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to, e.g. the Pro plan.</summary>
    public string? PlanHandle { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto Subscription { get; set; } = new();
}

public class ListMySubscriptionsRequest : BaseRequest { }

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
    /// <summary>Handle of the plan to move the subscription to.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchPlanBody
{
    public string? PlanHandle { get; set; }
}

public class CancelSubscriptionApiRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
}
