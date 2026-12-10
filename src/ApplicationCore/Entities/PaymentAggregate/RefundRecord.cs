using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// One refund attempt against a captured payment. The idempotency key is supplied by the
/// caller and is unique per order, so two distinct partial refunds use two distinct keys.
/// </summary>
public class RefundRecord : BaseEntity, IAggregateRoot
{
#pragma warning disable CS8618 // Required by Entity Framework
    private RefundRecord() { }
#pragma warning restore CS8618

    public RefundRecord(int paymentId, int orderId, string idempotencyKey, decimal amount, string currency)
    {
        PaymentId = paymentId;
        OrderId = orderId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = "PENDING";
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public int PaymentId { get; private set; }
    public int OrderId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string? PayPalRefundId { get; private set; }
    public string Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void RecordResult(string payPalRefundId, string status)
    {
        PayPalRefundId = payPalRefundId;
        Status = status;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
