using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    /// <summary>Caller-supplied idempotency key; unique per payment.</summary>
    public string CallerKey { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public string Status { get; set; } = "PENDING";
    public decimal Amount { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Pending / completed refunds count against what was captured.</summary>
    public bool CountsAgainstCapture => Status != "FAILED" && Status != "CANCELLED";
}
