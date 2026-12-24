using System.Text.Json.Serialization;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to. When omitted, the catalog's
    /// default (flagship) plan is used.
    /// </summary>
    public string? PlanHandle { get; set; }

    [JsonIgnore]
    public string? UserName { get; set; }

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}
