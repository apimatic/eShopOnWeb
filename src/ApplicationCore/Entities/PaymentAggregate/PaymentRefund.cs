using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund : BaseEntity, IAggregateRoot
{
    private PaymentRefund() { }

    public PaymentRefund(int orderPaymentId, int orderId, string idempotencyKey, decimal amount, string currency)
    {
        OrderPaymentId = orderPaymentId;
        OrderId = orderId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = "PENDING";
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderPaymentId { get; private set; }
    public int OrderId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string? PayPalRefundId { get; private set; }
    public string? Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void RecordPayPalResult(string? refundId, string status, decimal? amount)
    {
        if (!string.IsNullOrWhiteSpace(refundId))
        {
            PayPalRefundId = refundId;
        }
        Status = status;
        if (amount.HasValue)
        {
            Amount = amount.Value;
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkFailed(string status)
    {
        Status = status;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
