using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    public int OrderId { get; set; }

    /// <summary>Caller-supplied idempotency key, unique per order.</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
