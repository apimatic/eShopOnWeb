using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }

    /// <summary>The caller's idempotency key, hashed (fixed length, unique per payment).</summary>
    public string KeyHash { get; set; } = string.Empty;
    public string ProcessorRefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
