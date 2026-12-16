using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class RefundRecord : BaseEntity
{
    #pragma warning disable CS8618
    private RefundRecord() { }
    #pragma warning restore CS8618

    public RefundRecord(int paymentRecordId, string paypalRefundId, string idempotencyKey, decimal amount, string status, string? note)
    {
        PaymentRecordId = paymentRecordId;
        PayPalRefundId = paypalRefundId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Status = status;
        Note = note;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int PaymentRecordId { get; private set; }
    public string PayPalRefundId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public string Status { get; private set; }
    public string? Note { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
