using System;
using System.Collections.Generic;
using System.Linq;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class Payment : BaseEntity, IAggregateRoot
{
    private readonly List<PaymentRefund> _refunds = new List<PaymentRefund>();

    #pragma warning disable CS8618 // Required by Entity Framework
    private Payment() { }

    public Payment(int orderId, string buyerId, decimal amount, string currency)
    {
        Guard.Against.NullOrEmpty(buyerId, nameof(buyerId));
        Guard.Against.NullOrEmpty(currency, nameof(currency));
        Guard.Against.NegativeOrZero(amount, nameof(amount));

        OrderId = orderId;
        BuyerId = buyerId;
        Amount = amount;
        Currency = currency;
        Status = OrderPaymentStatus.AwaitingPayment;
    }

    public int OrderId { get; private set; }
    public string BuyerId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public OrderPaymentStatus Status { get; private set; } = OrderPaymentStatus.AwaitingPayment;

    public string? PayPalOrderId { get; private set; }
    public string? InvoiceId { get; private set; }
    public string? PendingPayPalRequestId { get; private set; }
    public string? SavedCardLast4 { get; private set; }
    public string? SavedCardBrand { get; private set; }

    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    public DateTimeOffset? CancelledAt { get; private set; }

    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public decimal RefundedAmount => _refunds.Sum(r => r.Amount);

    public decimal RemainingRefundableAmount =>
        Math.Max(0m, (CapturedAmount ?? 0m) - RefundedAmount);

    public void SetPendingPayPalRequestId(string requestId)
    {
        PendingPayPalRequestId = requestId;
    }

    public void PreparePayPalAttempt(string requestId, string invoiceId)
    {
        PendingPayPalRequestId = requestId;
        InvoiceId = invoiceId;
    }

    public void ClearPendingPayPalRequestId()
    {
        PendingPayPalRequestId = null;
    }

    public void MarkAuthorized(
        string payPalOrderId,
        string authorizationId,
        string? authorizationStatus,
        DateTimeOffset? authorizationCreatedAt,
        DateTimeOffset? authorizationExpiresAt,
        string invoiceId,
        string? cardBrand,
        string? cardLast4)
    {
        Guard.Against.NullOrEmpty(payPalOrderId, nameof(payPalOrderId));
        Guard.Against.NullOrEmpty(authorizationId, nameof(authorizationId));

        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = authorizationCreatedAt ?? DateTimeOffset.UtcNow;
        AuthorizationExpiresAt = authorizationExpiresAt;
        AuthorizedAt = DateTimeOffset.UtcNow;
        InvoiceId = invoiceId;
        SavedCardBrand = cardBrand;
        SavedCardLast4 = cardLast4;
        Status = OrderPaymentStatus.Authorized;
        PendingPayPalRequestId = null;
    }

    public void UpdateAuthorization(
        string authorizationId,
        string? authorizationStatus,
        DateTimeOffset? authorizationCreatedAt,
        DateTimeOffset? authorizationExpiresAt)
    {
        Guard.Against.NullOrEmpty(authorizationId, nameof(authorizationId));

        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = authorizationCreatedAt ?? AuthorizationCreatedAt;
        AuthorizationExpiresAt = authorizationExpiresAt;
    }

    public void MarkCaptured(
        string captureId,
        string? captureStatus,
        decimal capturedAmount,
        decimal payPalFee,
        decimal netAmount)
    {
        Guard.Against.NullOrEmpty(captureId, nameof(captureId));

        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        CapturedAt = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(AuthorizationId))
        {
            AuthorizationStatus = "CAPTURED";
        }

        Status = OrderPaymentStatus.Captured;
    }

    public void MarkCancelled(string? authorizationStatus)
    {
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }

        CancelledAt = DateTimeOffset.UtcNow;
        Status = OrderPaymentStatus.Cancelled;
        PendingPayPalRequestId = null;
    }

    public PaymentRefund AddRefund(
        string payPalRefundId,
        string idempotencyKey,
        decimal amount,
        string currency,
        string? status,
        DateTimeOffset createdAt)
    {
        Guard.Against.NullOrEmpty(payPalRefundId, nameof(payPalRefundId));
        Guard.Against.NullOrEmpty(idempotencyKey, nameof(idempotencyKey));
        Guard.Against.NegativeOrZero(amount, nameof(amount));

        var refund = new PaymentRefund(payPalRefundId, idempotencyKey, amount, currency, status, createdAt);
        _refunds.Add(refund);

        if (CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value)
        {
            Status = OrderPaymentStatus.Refunded;
            CaptureStatus = "REFUNDED";
        }
        else
        {
            Status = OrderPaymentStatus.PartiallyRefunded;
            CaptureStatus = "PARTIALLY_REFUNDED";
        }

        return refund;
    }

    public PaymentRefund? FindRefundByKey(string idempotencyKey)
    {
        return _refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
    }
}
