using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    /// <summary>The caller-supplied idempotency key (unique per order).</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public string RefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
