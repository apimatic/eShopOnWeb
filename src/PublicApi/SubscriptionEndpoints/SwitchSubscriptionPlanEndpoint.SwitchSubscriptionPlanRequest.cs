using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>From the route.</summary>
    [JsonIgnore]
    public int SubscriptionId { get; set; }

    /// <summary>Handle of the plan to move the subscription to (one returned by <c>GET /api/subscription-plans</c>).</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Accepted as an alias of <see cref="PlanHandle"/>.</summary>
    public string? NewPlanHandle { get; set; }

    public string? EffectivePlanHandle() => !string.IsNullOrWhiteSpace(PlanHandle) ? PlanHandle : NewPlanHandle;
}
