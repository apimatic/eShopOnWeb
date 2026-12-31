using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }

    /// <summary>Set by the endpoint from the bearer token, never from the body.</summary>
    [JsonIgnore]
    public Subscriber? Subscriber { get; set; }
}
