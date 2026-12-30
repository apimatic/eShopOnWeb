using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>Taken from the route; not part of the JSON body.</summary>
    [JsonIgnore]
    public int SubscriptionId { get; set; }

    /// <summary>Handle of the plan to move to (one of <c>GET /api/subscription-plans</c>).</summary>
    public string? PlanHandle { get; set; }
}
