using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class Refund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private Refund() { }

    public Refund(int paymentId, string currency, decimal amount, string status, string payPalRefundId, string idempotencyKey)
    {
        PaymentId = paymentId;
        Currency = currency;
        Amount = amount;
        Status = status;
        PayPalRefundId = payPalRefundId;
        IdempotencyKey = idempotencyKey;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public int PaymentId { get; private set; }
    public string Currency { get; private set; }
    public decimal Amount { get; private set; }
    public string Status { get; private set; }
    public string PayPalRefundId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
}
