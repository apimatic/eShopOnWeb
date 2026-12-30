using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : SubscriptionCallerRequest
{
    /// <summary>Taken from the route.</summary>
    [JsonIgnore]
    public int SubscriptionId { get; set; }

    /// <summary>Handle of the plan to move to — one returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}
