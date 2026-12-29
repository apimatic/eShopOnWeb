using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>One refund of an order's captured payment, keyed by the caller's idempotency key.</summary>
public class OrderRefund : BaseEntity
{
    public int OrderId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? RefundId { get; set; }
    /// <summary>"Pending" until PayPal answers, then PayPal's own status (COMPLETED, PENDING, ...).</summary>
    public string Status { get; set; } = "Pending";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
