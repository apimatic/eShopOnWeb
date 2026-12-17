using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsRequest : BaseRequest
{
    [JsonIgnore]
    public string UserIdentity { get; set; } = string.Empty;
}
