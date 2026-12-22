using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan (Maxio product) to subscribe to.</summary>
    public string ProductHandle { get; set; } = string.Empty;

    /// <summary>
    /// Resolved server-side from the caller's JWT; never bound from the request body.
    /// </summary>
    [JsonIgnore]
    public MaxioSubscriber? Subscriber { get; set; }
}