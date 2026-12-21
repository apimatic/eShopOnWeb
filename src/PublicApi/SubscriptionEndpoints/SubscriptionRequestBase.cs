using System.Threading;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Transport-only values supplied by the endpoint, never trusted from the request body.
/// </summary>
public abstract class SubscriptionRequestBase : BaseRequest
{
    [JsonIgnore]
    public string? CallerName { get; set; }

    [JsonIgnore]
    public CancellationToken HttpRequestAborted { get; set; }
}
