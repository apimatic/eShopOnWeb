using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    public int OrderId { get; set; }

    /// <summary>The caller-supplied idempotency key, hashed (unique per order).</summary>
    public string CallerKeyHash { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
