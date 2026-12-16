using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class Payment : BaseEntity
{
    private readonly List<PaymentRefund> _refunds = new();

    #pragma warning disable CS8618 // Required by Entity Framework
    private Payment() { }

    public int OrderId { get; private set; }
    public string Provider { get; private set; } = "PayPal";
    public string Currency { get; private set; }
    public decimal Amount { get; private set; }
    public OrderPaymentStatus Status { get; private set; } = OrderPaymentStatus.AwaitingPayment;

    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    public decimal RefundedAmount { get; private set; }
    public int AttemptCount { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; private set; } = DateTimeOffset.UtcNow;

    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public static Payment Create(int orderId, string currency, decimal amount)
    {
        return new Payment
        {
            OrderId = orderId,
            Currency = currency,
            Amount = amount,
            Status = OrderPaymentStatus.AwaitingPayment,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    public int BeginPaymentAttempt()
    {
        AttemptCount++;
        UpdatedAt = DateTimeOffset.UtcNow;
        return AttemptCount;
    }

    public void SetPayPalOrderId(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetAmountAndCurrency(decimal amount, string currency)
    {
        Amount = amount;
        Currency = currency;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void ClearPayPalOrderId()
    {
        PayPalOrderId = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkAuthorized(string authorizationId, string? authorizationStatus, decimal amount,
        DateTimeOffset? createdAt, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = createdAt ?? DateTimeOffset.UtcNow;
        AuthorizationExpiresAt = expiresAt;
        Amount = amount;
        Status = OrderPaymentStatus.Authorized;
        LastError = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RenewAuthorization(string authorizationId, string? authorizationStatus,
        DateTimeOffset? createdAt, DateTimeOffset? expiresAt)
    {
        if (!string.IsNullOrWhiteSpace(authorizationId))
        {
            AuthorizationId = authorizationId;
        }
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = createdAt ?? DateTimeOffset.UtcNow;
        AuthorizationExpiresAt = expiresAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkCaptured(string captureId, string? captureStatus, decimal capturedAmount,
        decimal? feeAmount, decimal? netAmount, DateTimeOffset? capturedAt)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = feeAmount;
        NetAmount = netAmount;
        CapturedAt = capturedAt ?? DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(AuthorizationId))
        {
            AuthorizationStatus = "CAPTURED";
        }
        Status = OrderPaymentStatus.Captured;
        LastError = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkVoided(string? authorizationStatus)
    {
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }
        Status = OrderPaymentStatus.Voided;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkCancelled()
    {
        Status = OrderPaymentStatus.Cancelled;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordFailure(string message)
    {
        LastError = message;
        Status = OrderPaymentStatus.PaymentFailed;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public PaymentRefund AddRefund(string payPalRefundId, string idempotencyKey, string requestId,
        decimal amount, string currency, string? status, decimal totalRefundedAmount)
    {
        var refund = new PaymentRefund(Id, OrderId, payPalRefundId, idempotencyKey,
            requestId, amount, currency, status ?? "COMPLETED");
        _refunds.Add(refund);
        RefundedAmount = totalRefundedAmount;
        Status = CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value
            ? OrderPaymentStatus.Refunded
            : OrderPaymentStatus.PartiallyRefunded;
        UpdatedAt = DateTimeOffset.UtcNow;
        return refund;
    }

    public void SetRefundedAmount(decimal totalRefundedAmount)
    {
        RefundedAmount = totalRefundedAmount;
        Status = CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value
            ? OrderPaymentStatus.Refunded
            : OrderPaymentStatus.PartiallyRefunded;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public decimal RemainingRefundableAmount()
    {
        var captured = CapturedAmount ?? 0m;
        var remaining = captured - RefundedAmount;
        return remaining > 0m ? remaining : 0m;
    }
}
