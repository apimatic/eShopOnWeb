using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A refund of a captured payment, unique per (order, caller supplied idempotency key).</summary>
public class OrderRefund : BaseEntity
{
    public int OrderId { get; set; }
    public string CallerKey { get; set; } = string.Empty;
    public string PayPalRequestId { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public string Status { get; set; } = "Pending";
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
