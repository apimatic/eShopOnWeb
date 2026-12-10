using System;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderResponse : BaseResponse
{
    public RefundOrderResponse(Guid correlationId) : base(correlationId) { }

    public RefundOrderResponse() { }

    /// <summary>PayPal's id for the refund.</summary>
    public string? RefundId { get; set; }
    public int OrderId { get; set; }
    public RefundDto Refund { get; set; } = new();
    public OrderDto Order { get; set; } = new();
}
