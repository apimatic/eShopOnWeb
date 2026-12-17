using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class Refund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private Refund() { }

    public Refund(
        int paymentId,
        string? payPalRefundId,
        string idempotencyKey,
        decimal amount,
        string currency,
        string status,
        string? reason)
    {
        PaymentId = paymentId;
        PayPalRefundId = payPalRefundId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = status;
        Reason = reason;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int PaymentId { get; private set; }
    public Payment? Payment { get; private set; }
    public string? PayPalRefundId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string Status { get; private set; }
    public string? Reason { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void UpdateStatus(string status)
    {
        if (!string.IsNullOrWhiteSpace(status))
        {
            Status = status;
        }
    }
}
