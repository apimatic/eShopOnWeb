using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class OrderRefund : BaseEntity
{
    #pragma warning disable CS8618
    private OrderRefund() { }

    public OrderRefund(int orderId,
        string payPalRefundId,
        decimal amount,
        string currency,
        string status,
        string idempotencyKey,
        DateTimeOffset createdAt,
        decimal? payPalFee = null,
        decimal? netAmount = null)
    {
        OrderId = orderId;
        PayPalRefundId = payPalRefundId;
        Amount = amount;
        Currency = currency;
        Status = status;
        IdempotencyKey = idempotencyKey;
        CreatedAt = createdAt;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
    }

    public int OrderId { get; private set; }
    public string PayPalRefundId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string Status { get; private set; }
    public string IdempotencyKey { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }

    public void UpdateStatus(string status)
    {
        Status = status;
    }
}
