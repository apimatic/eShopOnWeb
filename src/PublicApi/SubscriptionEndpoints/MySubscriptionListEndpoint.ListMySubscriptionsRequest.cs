using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    /// <summary>Set by the endpoint from the validated JWT — never bound from the request.</summary>
    [JsonIgnore]
    public string? UserId { get; set; }
}