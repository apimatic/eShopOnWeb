using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class Payment : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private Payment() { }

    public Payment(int orderId, string currency, decimal amount)
    {
        OrderId = orderId;
        Currency = currency;
        Amount = amount;
        Status = PaymentStatus.AwaitingPayment;
        InvoiceReference = $"ESHOP-{orderId}-{Guid.NewGuid():N}";
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public Order? Order { get; private set; }
    public string Currency { get; private set; }
    public decimal Amount { get; private set; }
    public string InvoiceReference { get; private set; }
    public PaymentStatus Status { get; private set; } = PaymentStatus.AwaitingPayment;

    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public decimal? AuthorizedAmount { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? AuthorizationRequestId { get; private set; }
    public int AuthorizationAttempt { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public string? CaptureRequestId { get; private set; }
    public int CaptureAttempt { get; private set; }

    public decimal RefundedAmount { get; private set; }
    public int? SavedPaymentMethodId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private readonly List<Refund> _refunds = new();
    public IReadOnlyCollection<Refund> Refunds => _refunds.AsReadOnly();

    public decimal RemainingRefundableAmount()
    {
        var captured = CapturedAmount ?? 0m;
        var remaining = captured - RefundedAmount;
        return remaining < 0m ? 0m : remaining;
    }

    public string BeginAuthorizationAttempt(string requestId)
    {
        AuthorizationAttempt++;
        AuthorizationRequestId = requestId;
        UpdatedAt = DateTimeOffset.UtcNow;
        return requestId;
    }

    public void MarkAuthorizationFailed(string? reason)
    {
        Status = PaymentStatus.Failed;
        AuthorizationStatus = "FAILED";
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordAuthorization(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        decimal authorizedAmount,
        DateTimeOffset? expiresAt,
        int? savedPaymentMethodId)
    {
        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizedAmount = authorizedAmount;
        AuthorizationExpiresAt = expiresAt;
        SavedPaymentMethodId = savedPaymentMethodId;
        Status = PaymentStatus.Authorized;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordReauthorization(
        string authorizationId,
        string authorizationStatus,
        decimal? authorizedAmount,
        DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        if (authorizedAmount.HasValue)
        {
            AuthorizedAmount = authorizedAmount.Value;
        }
        AuthorizationExpiresAt = expiresAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public string BeginCaptureAttempt(string requestId)
    {
        CaptureAttempt++;
        CaptureRequestId = requestId;
        UpdatedAt = DateTimeOffset.UtcNow;
        return requestId;
    }

    public void RecordCapture(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal? paypalFee,
        decimal? netAmount)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        AuthorizationStatus = "CAPTURED";
        Status = PaymentStatus.Captured;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordVoid(string? authorizationStatus = "VOIDED")
    {
        AuthorizationStatus = authorizationStatus ?? "VOIDED";
        Status = PaymentStatus.Voided;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Refund RecordRefund(
        string? payPalRefundId,
        string idempotencyKey,
        decimal amount,
        string status,
        string? reason)
    {
        var refund = new Refund(
            Id,
            payPalRefundId,
            idempotencyKey,
            amount,
            Currency,
            status,
            reason);
        _refunds.Add(refund);
        RefundedAmount += amount;
        if (CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value)
        {
            Status = PaymentStatus.Refunded;
        }
        else
        {
            Status = PaymentStatus.PartiallyRefunded;
        }
        UpdatedAt = DateTimeOffset.UtcNow;
        return refund;
    }
}
