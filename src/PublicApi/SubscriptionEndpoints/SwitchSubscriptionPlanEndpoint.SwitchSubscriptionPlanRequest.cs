using System.Text.Json.Serialization;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to (one returned by GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }

    [JsonIgnore]
    public int SubscriptionId { get; set; }

    /// <summary>The caller, taken from the JWT — never from the body.</summary>
    [JsonIgnore]
    public string UserName { get; set; } = string.Empty;

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}
