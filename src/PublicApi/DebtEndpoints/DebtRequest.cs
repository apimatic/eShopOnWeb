using System.Text.Json.Serialization;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Base of the debt requests: the shopper comes from the JWT, never from the body, and the route
/// fills these in before calling the endpoint's <c>HandleAsync</c>.
/// </summary>
public abstract class DebtRequest : BaseRequest
{
    /// <summary>The signed-in shopper (JWT user name); null when the token carries none.</summary>
    [JsonIgnore]
    public string? BuyerId { get; set; }

    /// <summary>Signalled when the caller hangs up; only reads observe it, never writes.</summary>
    [JsonIgnore]
    public CancellationToken RequestAborted { get; set; }
}
