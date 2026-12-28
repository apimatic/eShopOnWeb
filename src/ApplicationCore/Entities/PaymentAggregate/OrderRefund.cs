using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class OrderRefund
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    /// <summary>Caller-supplied idempotency key (unique per order).</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public string PayPalRefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
