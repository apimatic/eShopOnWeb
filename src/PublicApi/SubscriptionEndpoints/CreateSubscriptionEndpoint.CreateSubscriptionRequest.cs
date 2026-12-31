using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by GET api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Taken from the bearer token, never from the request body.</summary>
    [JsonIgnore]
    internal Subscriber? Subscriber { get; set; }
}
