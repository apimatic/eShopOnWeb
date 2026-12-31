using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan, as returned by GET api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Taken from the caller's token, never from the request body.</summary>
    [JsonIgnore]
    public Subscriber? Subscriber { get; set; }
}
