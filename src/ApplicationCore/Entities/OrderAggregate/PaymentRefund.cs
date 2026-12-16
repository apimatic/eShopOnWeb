using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentRefund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    public PaymentRefund(
        int orderPaymentId,
        string providerRefundId,
        string idempotencyKey,
        decimal amount,
        string currency,
        string status,
        string? note)
    {
        OrderPaymentId = orderPaymentId;
        ProviderRefundId = providerRefundId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = status;
        Note = note;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderPaymentId { get; private set; }
    public string ProviderRefundId { get; private set; } = string.Empty;
    public string IdempotencyKey { get; private set; } = string.Empty;
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public string Status { get; private set; } = string.Empty;
    public string? Note { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
