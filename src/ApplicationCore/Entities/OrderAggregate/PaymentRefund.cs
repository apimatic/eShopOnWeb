using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentRefund
{
    private PaymentRefund()
    {
        IdempotencyKey = string.Empty;
        Status = "Pending";
    }

    public PaymentRefund(int orderId, string idempotencyKey, decimal amount, string payPalRequestId)
    {
        OrderId = orderId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        PayPalRequestId = payPalRequestId;
        Status = "Pending";
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public string PayPalRequestId { get; private set; } = string.Empty;
    public string? PayPalRefundId { get; private set; }
    public decimal Amount { get; private set; }
    public string Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public void MarkCompleted(string payPalRefundId, string status, decimal amount)
    {
        PayPalRefundId = payPalRefundId;
        Status = status;
        Amount = amount;
        CompletedAt = DateTimeOffset.UtcNow;
    }

    public void MarkUnknown()
    {
        Status = "Unknown";
    }

    public void MarkFailed(string status)
    {
        Status = status;
    }
}
