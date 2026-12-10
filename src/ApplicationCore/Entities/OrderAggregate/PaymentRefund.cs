using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentRefund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    public PaymentRefund(string idempotencyKey, decimal amount, string currency, DateTimeOffset now)
    {
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = RefundStatus.Requested;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public int PaymentId { get; private set; }
    /// <summary>The caller-supplied idempotency key this refund was requested under.</summary>
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public RefundStatus Status { get; private set; }
    /// <summary>The PayPal-Request-Id sent with the refund call (replayed to settle an unknown outcome).</summary>
    public string? PayPalRequestId { get; private set; }
    public string? PayPalRefundId { get; private set; }
    public string? PayPalStatus { get; private set; }
    public string? FailureReason { get; private set; }
    public string? PayPalDebugId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Counts against the refundable balance (anything not definitively failed).</summary>
    public bool IsReserved => Status != RefundStatus.Failed;

    public void AssignRequestId(string requestId) => PayPalRequestId = requestId;

    public void RecordResult(string payPalRefundId, string payPalStatus, RefundStatus status, DateTimeOffset now)
    {
        PayPalRefundId = payPalRefundId;
        PayPalStatus = payPalStatus;
        Status = status;
        FailureReason = null;
        UpdatedAt = now;
    }

    public void MarkFailed(string reason, string? debugId, DateTimeOffset now)
    {
        Status = RefundStatus.Failed;
        FailureReason = reason;
        PayPalDebugId = debugId;
        UpdatedAt = now;
    }

    public void MarkUnknown(string reason, DateTimeOffset now)
    {
        Status = RefundStatus.Unknown;
        FailureReason = reason;
        UpdatedAt = now;
    }
}
