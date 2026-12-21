using System.Threading;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionsEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to, e.g. "eshop-pro".</summary>
    public string? PlanHandle { get; set; }

    [JsonIgnore]
    public string? UserKey { get; set; }

    [JsonIgnore]
    public string? Email { get; set; }

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}
