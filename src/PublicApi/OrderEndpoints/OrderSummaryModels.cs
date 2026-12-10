using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class MyOrdersResponse : BaseResponse
{
    public List<OrderSummaryResponse> Orders { get; set; } = new();
}

public class OrderSummaryResponse
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string OrderStatus { get; set; } = string.Empty;
    public int ItemCount { get; set; }
    public PaymentStateResponse? Payment { get; set; }
}
