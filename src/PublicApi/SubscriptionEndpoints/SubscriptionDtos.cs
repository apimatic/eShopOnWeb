using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse
{
    public IReadOnlyList<PlanDto> Plans { get; set; } = new List<PlanDto>();
}

public class ListMySubscriptionsResponse
{
    public IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = new List<SubscriptionDto>();
}

public class SubscribeRequest
{
    /// <summary>Handle of the plan to subscribe to (one returned by GET api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest
{
    /// <summary>Handle of the plan to move the subscription to.</summary>
    public string? PlanHandle { get; set; }
}

public class SubscriptionResponse
{
    public SubscriptionDto Subscription { get; set; } = new();
}
