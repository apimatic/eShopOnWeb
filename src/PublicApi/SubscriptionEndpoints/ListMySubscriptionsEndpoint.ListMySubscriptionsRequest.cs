using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    /// <summary>
    /// The authenticated user's account identifier. Populated by the endpoint from the
    /// JWT bearer token — never bound from the request query.
    /// </summary>
    [JsonIgnore]
    public string? UserName { get; set; }
}