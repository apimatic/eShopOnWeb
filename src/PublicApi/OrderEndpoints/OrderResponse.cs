using System;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class OrderResponse : BaseResponse
{
    public OrderResponse(Guid correlationId) : base(correlationId) { }

    public OrderResponse() { }

    public int OrderId { get; set; }
    public OrderDto Order { get; set; } = new();
}
