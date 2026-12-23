using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan, as returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Set by the endpoint from the bearer token; never read from the request body.</summary>
    [JsonIgnore]
    public Shopper? Shopper { get; set; }
}
