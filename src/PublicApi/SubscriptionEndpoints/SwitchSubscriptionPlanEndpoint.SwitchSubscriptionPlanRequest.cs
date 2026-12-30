using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to, as listed by <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>From the route.</summary>
    [JsonIgnore]
    public int SubscriptionId { get; set; }

    /// <summary>The caller, resolved from the JWT — never from the request body.</summary>
    [JsonIgnore]
    public Subscriber? Subscriber { get; set; }
}
