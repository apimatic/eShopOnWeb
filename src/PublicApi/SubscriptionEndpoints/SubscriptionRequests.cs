using System.Text.Json.Serialization;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Carries the caller identity (from the JWT) and the request's cancellation token.</summary>
public abstract class SubscriptionCallerRequest : BaseRequest
{
    [JsonIgnore] public string UserName { get; set; } = "";
    [JsonIgnore] public CancellationToken Cancellation { get; set; }
}

public class SubscribeRequest : SubscriptionCallerRequest
{
    /// <summary>Handle of the plan to subscribe to. Defaults to the Pro plan when omitted.</summary>
    public string? PlanHandle { get; set; }
}

public class SubscribeBody
{
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionBody
{
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : SubscriptionCallerRequest
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
}

public class CancelSubscriptionRequest : SubscriptionCallerRequest
{
    public int SubscriptionId { get; set; }
}

public class ListPlansRequest : SubscriptionCallerRequest { }

public class ListMySubscriptionsRequest : SubscriptionCallerRequest { }
