using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to, as returned by GET api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Set by the endpoint from the access token; never read from the body.</summary>
    [JsonIgnore]
    public Subscriber? Subscriber { get; set; }
}
