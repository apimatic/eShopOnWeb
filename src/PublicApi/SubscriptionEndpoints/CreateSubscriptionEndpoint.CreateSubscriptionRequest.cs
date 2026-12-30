using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : SubscriptionRequestBase
{
    /// <summary>Handle of the plan to subscribe to, as listed by <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>The caller's e-mail, resolved server-side from their account (never from the body).</summary>
    [JsonIgnore]
    public string? Email { get; set; }
}
