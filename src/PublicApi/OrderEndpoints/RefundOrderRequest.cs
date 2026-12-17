using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }

    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal? Amount { get; set; }
}
