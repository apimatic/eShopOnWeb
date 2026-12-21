using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class LinkDebtsRequest : BaseRequest
{
    /// <summary>The shopper's Spinwheel user ID.</summary>
    public string? UserId { get; set; }

    [JsonIgnore]
    public string? ShopperName { get; set; }
}
