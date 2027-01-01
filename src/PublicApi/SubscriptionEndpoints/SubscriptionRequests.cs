using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListPlansRequest : BaseRequest
{
    public CancellationToken Cancellation { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (must be one returned by GET api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the new plan.</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>Internal carrier: the body request plus who is calling (from the JWT) and the route values.</summary>
public class SubscriptionCall : BaseRequest
{
    public string UserName { get; set; } = "";
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public CancellationToken Cancellation { get; set; }
}
