using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeSubscriptionRequest : BaseRequest
{
    [JsonPropertyName("planHandle")]
    public string PlanHandle { get; set; } = string.Empty;
}
