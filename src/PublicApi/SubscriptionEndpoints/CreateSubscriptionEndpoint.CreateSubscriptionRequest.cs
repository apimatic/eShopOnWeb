using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to, as returned by <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }

    // Set by the endpoint from the token; never read from the body.
    [JsonIgnore]
    public Subscriber? Subscriber { get; set; }

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}
