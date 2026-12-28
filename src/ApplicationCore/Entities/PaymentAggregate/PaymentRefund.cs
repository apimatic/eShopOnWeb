using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    public int OrderId { get; set; }
    /// <summary>The caller-supplied idempotency key (unique per order).</summary>
    public string CallerKey { get; set; } = string.Empty;
    public string PayPalRefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
