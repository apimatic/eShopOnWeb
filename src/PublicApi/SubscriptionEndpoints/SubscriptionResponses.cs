using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }

    public List<PlanDto> Plans { get; set; } = new();

    /// <summary>False when the plan catalog was cut short; the list may be missing plans.</summary>
    public bool IsComplete { get; set; } = true;
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }

    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
