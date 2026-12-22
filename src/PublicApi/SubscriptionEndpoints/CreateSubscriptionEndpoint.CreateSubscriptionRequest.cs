using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan (Maxio product) to subscribe to, e.g. the handle of a
    /// product in the configured product family.
    /// </summary>
    public string ProductHandle { get; set; } = string.Empty;

    /// <summary>
    /// The authenticated shopper, resolved server-side from the JWT. Excluded from
    /// request-body binding so clients can never spoof it.
    /// </summary>
    [JsonIgnore]
    public CurrentShopper? Shopper { get; set; }
}