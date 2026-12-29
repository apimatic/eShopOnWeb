using System.Text.Json.Serialization;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Body of POST /api/subscriptions</summary>
public class SubscribeBody
{
    public string? PlanHandle { get; set; }
}

/// <summary>Body of POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchPlanBody
{
    public string? PlanHandle { get; set; }
}

/// <summary>Caller context: identity always comes from the validated token, never from the body.</summary>
public class SubscriptionRequest : BaseRequest
{
    [JsonIgnore] public string? UserName { get; set; }
    [JsonIgnore] public int SubscriptionId { get; set; }
    [JsonIgnore] public string? PlanHandle { get; set; }
    [JsonIgnore] public CancellationToken Cancellation { get; set; }
}
