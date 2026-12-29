using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class OrderRefund : BaseEntity
{
    public int OrderPaymentId { get; private set; }
    /// <summary>Caller-supplied idempotency key (unique per order).</summary>
    public string IdempotencyKey { get; private set; } = string.Empty;
    public decimal Amount { get; private set; }
    public int Attempt { get; set; }
    public string? PayPalRefundId { get; set; }
    /// <summary>"REQUESTED" until PayPal answers, then PayPal's own refund status.</summary>
    public string Status { get; set; } = RequestedStatus;
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;

    public const string RequestedStatus = "REQUESTED";

    private OrderRefund() { }

    public OrderRefund(string idempotencyKey, decimal amount)
    {
        IdempotencyKey = idempotencyKey;
        Amount = amount;
    }

    public bool CountsAgainstCapture() =>
        !(string.Equals(Status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
          string.Equals(Status, "CANCELLED", StringComparison.OrdinalIgnoreCase) ||
          string.Equals(Status, "REJECTED", StringComparison.OrdinalIgnoreCase));
}
