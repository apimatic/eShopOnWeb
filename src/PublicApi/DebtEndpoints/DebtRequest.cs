using System.Text.Json.Serialization;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Base of the debt-manager requests. The caller's identity is taken from the JWT, never from the body.
/// </summary>
public abstract class DebtRequest : BaseRequest
{
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;

    [JsonIgnore]
    public CancellationToken RequestAborted { get; set; }
}
