using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Body of POST /api/subscriptions.</summary>
public class SubscribeBody
{
    public string? PlanHandle { get; set; }
}

/// <summary>Body of POST /api/subscriptions/{id}/switch.</summary>
public class SwitchPlanBody
{
    public string? PlanHandle { get; set; }
}

/// <summary>Internal request: the user always comes from the validated token, never from the body.</summary>
public class SubscriptionRequest : BaseRequest
{
    [JsonIgnore] public string UserName { get; set; } = "";
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
}
