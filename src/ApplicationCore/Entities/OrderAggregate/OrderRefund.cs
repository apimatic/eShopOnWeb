using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class OrderRefund : BaseEntity
{
    private OrderRefund()
    {
        RefundId = string.Empty;
        IdempotencyKey = string.Empty;
        Currency = string.Empty;
        Status = string.Empty;
    }

    public OrderRefund(
        int orderId,
        string refundId,
        string idempotencyKey,
        decimal amount,
        string currency,
        string status,
        DateTimeOffset createdAt)
    {
        OrderId = orderId;
        RefundId = refundId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = status;
        CreatedAt = createdAt;
    }

    public int OrderId { get; private set; }
    public string RefundId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void UpdateStatus(string status)
    {
        Status = status;
    }
}
