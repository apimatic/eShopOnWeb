using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to, as returned by GET /api/subscription-plans.
    /// Handles are stable identifiers (unlike numeric Maxio ids).
    /// </summary>
    public string ProductHandle { get; set; } = string.Empty;

    /// <summary>
    /// The authenticated user's account identifier. Populated by the endpoint from the
    /// JWT bearer token — never bound from the request body.
    /// </summary>
    [JsonIgnore]
    public string? UserName { get; set; }
}