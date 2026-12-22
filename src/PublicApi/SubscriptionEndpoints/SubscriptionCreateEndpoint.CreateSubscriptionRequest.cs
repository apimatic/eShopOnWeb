using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan (Maxio product) to subscribe to, e.g. "eshop-pro".
    /// Either <see cref="ProductHandle"/> or <see cref="ProductId"/> is required.
    /// </summary>
    public string? ProductHandle { get; init; }

    /// <summary>
    /// Id of the plan (Maxio product) to subscribe to. Either <see cref="ProductHandle"/> or
    /// <see cref="ProductId"/> is required.
    /// </summary>
    public long? ProductId { get; init; }

    /// <summary>Set by the endpoint from the validated JWT — never bound from the request body.</summary>
    [JsonIgnore]
    public string? UserId { get; set; }

    /// <summary>Set by the endpoint from the validated JWT — never bound from the request body.</summary>
    [JsonIgnore]
    public string? UserName { get; set; }
}