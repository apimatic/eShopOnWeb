using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public System.Collections.Generic.IReadOnlyList<PlanView> Plans { get; set; } = System.Array.Empty<PlanView>();
    public bool Truncated { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to.</summary>
    public string PlanHandle { get; set; } = "";
}

public class SwitchSubscriptionBody : BaseRequest
{
    /// <summary>Handle of the plan to move the subscription to.</summary>
    public string PlanHandle { get; set; } = "";
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionView? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }
    public System.Collections.Generic.IReadOnlyList<SubscriptionView> Subscriptions { get; set; } = System.Array.Empty<SubscriptionView>();
}
