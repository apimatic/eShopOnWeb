using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>A refund of a captured order payment. (OrderId, IdempotencyKey) is unique.</summary>
public class OrderRefund : BaseEntity
{
    public int OrderId { get; set; }
    /// <summary>Caller-supplied idempotency key.</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    /// <summary>Request id sent to PayPal for this refund (derived from order + key).</summary>
    public string PayPalRequestId { get; set; } = string.Empty;
    /// <summary>Null until PayPal has answered.</summary>
    public string? PayPalRefundId { get; set; }
    public string Status { get; set; } = "PENDING";
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
