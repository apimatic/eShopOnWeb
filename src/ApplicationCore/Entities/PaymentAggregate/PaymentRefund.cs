using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    /// <summary>SHA-256 (hex) of the caller's idempotency key, scoped to the payment.</summary>
    public string KeyHash { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string PayPalRefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
