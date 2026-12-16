using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class RefundRecord
{
    public int Id { get; private set; }
    public int OrderId { get; private set; }
    public string IdempotencyKey { get; private set; } = string.Empty;
    public string? PayPalRefundId { get; private set; }
    public string? CustomId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public string Status { get; private set; } = "Pending";
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; private set; } = DateTimeOffset.UtcNow;

    private RefundRecord() { }

    public RefundRecord(int orderId, string idempotencyKey, string customId, decimal amount, string currency)
    {
        OrderId = orderId;
        IdempotencyKey = idempotencyKey;
        CustomId = customId;
        Amount = amount;
        Currency = currency;
    }

    public void Complete(string? paypalRefundId, string? status)
    {
        PayPalRefundId = paypalRefundId;
        Status = status ?? "COMPLETED";
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkFailed(string? status)
    {
        Status = status ?? "FAILED";
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
