using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund : BaseEntity
{
    public int OrderId { get; set; }
    /// <summary>Caller-supplied idempotency key, unique per order.</summary>
    public string CallerKey { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string? RefundId { get; set; }
    public string Status { get; set; } = "Pending";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
