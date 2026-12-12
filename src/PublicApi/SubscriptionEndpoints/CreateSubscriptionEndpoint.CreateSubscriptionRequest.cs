using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The handle of the plan to subscribe to, as listed by GET /api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>Set from the caller's access token; never read from the request body.</summary>
    [JsonIgnore]
    public string UserName { get; set; } = string.Empty;
}
