using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class OrderActionRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }

    public OrderActionRequest()
    {
    }

    public OrderActionRequest(int orderId)
    {
        OrderId = orderId;
    }
}
