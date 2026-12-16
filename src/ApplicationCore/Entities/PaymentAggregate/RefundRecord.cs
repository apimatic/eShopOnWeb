using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class RefundRecord : BaseEntity
{
    private RefundRecord() { }

    public RefundRecord(int orderId, int paymentRecordId, string payPalRefundId, string idempotencyKey, decimal amount, string currency, string status)
    {
        OrderId = orderId;
        PaymentRecordId = paymentRecordId;
        PayPalRefundId = payPalRefundId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = status;
    }

    public int OrderId { get; private set; }
    public int PaymentRecordId { get; private set; }
    public string PayPalRefundId { get; private set; } = string.Empty;
    public string IdempotencyKey { get; private set; } = string.Empty;
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public string Status { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
}
