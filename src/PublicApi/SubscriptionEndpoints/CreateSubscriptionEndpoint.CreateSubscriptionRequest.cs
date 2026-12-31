using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }

    /// <summary>Filled in from the JWT; never bound from the request body.</summary>
    [JsonIgnore]
    public Subscriber? Subscriber { get; set; }
}
