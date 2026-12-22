using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (e.g. "eshop-pro"). Mutually exclusive with PlanId.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Id of the plan to subscribe to. Mutually exclusive with PlanHandle.</summary>
    public long? PlanId { get; set; }

    /// <summary>
    /// Populated by the endpoint from the verified JWT — never accepted from the request body.
    /// </summary>
    [JsonIgnore]
    public string UserReference { get; set; } = string.Empty;

    [JsonIgnore]
    public string? Email { get; set; }
}