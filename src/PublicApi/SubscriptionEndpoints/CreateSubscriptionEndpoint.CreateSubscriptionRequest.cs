using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Stable Maxio plan handle. When omitted, the oldest plan in the
    /// configured product family is used.
    /// </summary>
    public string? PlanHandle { get; set; }

    [JsonIgnore]
    public string? UserId { get; set; }

    [JsonIgnore]
    public string? Email { get; set; }
}