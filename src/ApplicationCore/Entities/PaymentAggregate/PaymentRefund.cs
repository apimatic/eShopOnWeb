using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund : BaseEntity
{
#pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }
#pragma warning restore CS8618

    public PaymentRefund(string idempotencyKey, decimal amount)
    {
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Status = "REQUESTED";
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderPaymentId { get; private set; }
    /// <summary>Caller-supplied idempotency key, unique per order.</summary>
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public int Attempt { get; set; }
    public string? PayPalRefundId { get; set; }
    /// <summary>REQUESTED (not yet acknowledged by PayPal), or PayPal's status (PENDING, COMPLETED, FAILED, CANCELLED).</summary>
    public string Status { get; set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public bool CountsAgainstCapture()
        => !(Status == "FAILED" || Status == "CANCELLED" || Status == "REJECTED");
}
