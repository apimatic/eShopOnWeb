using System.Text.Json.Serialization;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to, as listed by <c>GET /api/subscription-plans</c>.
    /// Handles are stable across Maxio re-seeds; numeric ids are not.
    /// </summary>
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>
    /// The caller, attached by the endpoint from the verified JWT. Never accepted from the client.
    /// </summary>
    [JsonIgnore]
    public Subscriber? Subscriber { get; set; }
}