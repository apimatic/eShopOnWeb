using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class OrderRefund : BaseEntity
{
    public int OrderId { get; set; }
    /// <summary>Digest of the caller-supplied idempotency key; unique per order.</summary>
    public string KeyDigest { get; set; } = string.Empty;
    public string PayPalRefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
