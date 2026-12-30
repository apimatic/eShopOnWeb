using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : SubscriptionRequestBase
{
    /// <summary>Handle of the plan to move to, as listed by <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>From the route.</summary>
    [JsonIgnore]
    public int SubscriptionId { get; set; }
}
