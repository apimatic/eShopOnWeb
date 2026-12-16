using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class RefundRecord : BaseEntity
{
    private RefundRecord() { }

    public RefundRecord(
        int orderId,
        string idempotencyKey,
        string payPalRefundId,
        decimal amount,
        string currency,
        string status,
        decimal? payPalFee,
        decimal? netAmount,
        string? note)
    {
        OrderId = orderId;
        IdempotencyKey = idempotencyKey;
        PayPalRefundId = payPalRefundId;
        Amount = amount;
        Currency = currency;
        Status = status;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        Note = note;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string IdempotencyKey { get; private set; } = string.Empty;
    public string PayPalRefundId { get; private set; } = string.Empty;
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public string Status { get; private set; } = string.Empty;
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public string? Note { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
