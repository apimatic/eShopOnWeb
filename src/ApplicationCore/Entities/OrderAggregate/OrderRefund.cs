using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class OrderRefund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private OrderRefund() { }

    public OrderRefund(
        int orderId,
        string payPalRefundId,
        decimal amount,
        string status,
        string idempotencyKey,
        string? reason,
        decimal? payPalFee,
        decimal? netAmount,
        DateTimeOffset createdAt)
    {
        OrderId = orderId;
        PayPalRefundId = payPalRefundId;
        Amount = amount;
        Status = status;
        IdempotencyKey = idempotencyKey;
        Reason = reason;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        CreatedAt = createdAt;
    }

    public int OrderId { get; private set; }
    public string PayPalRefundId { get; private set; }
    public decimal Amount { get; private set; }
    public string Status { get; private set; }
    public string IdempotencyKey { get; private set; }
    public string? Reason { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
