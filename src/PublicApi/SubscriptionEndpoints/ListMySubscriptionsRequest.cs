using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    /// <summary>
    /// Populated by the endpoint from the verified JWT — never from the request.
    /// </summary>
    [JsonIgnore]
    public string UserReference { get; set; } = string.Empty;
}