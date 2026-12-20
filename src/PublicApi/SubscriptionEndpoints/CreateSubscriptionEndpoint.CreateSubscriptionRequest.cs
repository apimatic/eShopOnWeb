using System.Text.Json.Serialization;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle from GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }

    // Populated by the endpoint from the JWT; never accepted from the body.
    [JsonIgnore]
    public string? UserId { get; set; }

    [JsonIgnore]
    public string? Email { get; set; }

    [JsonIgnore]
    public CancellationToken RequestAborted { get; set; }
}
