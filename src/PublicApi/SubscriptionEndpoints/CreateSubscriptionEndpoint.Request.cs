using System.Text.Json.Serialization;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle returned by GET /api/subscription-plans. When omitted, the first plan
    /// offered by the configured family is used as the catalog-driven default.
    /// </summary>
    public string? PlanHandle { get; init; }

    [JsonIgnore]
    public string UserId { get; set; } = string.Empty;

    [JsonIgnore]
    public string UserEmail { get; set; } = string.Empty;

    [JsonIgnore]
    public CancellationToken Cancellation { get; set; }
}
