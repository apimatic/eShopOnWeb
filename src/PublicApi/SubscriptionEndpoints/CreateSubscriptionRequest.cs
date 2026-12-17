using System.Text.Json.Serialization;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;

    [JsonIgnore]
    public CustomerProfile? Profile { get; set; }
}
