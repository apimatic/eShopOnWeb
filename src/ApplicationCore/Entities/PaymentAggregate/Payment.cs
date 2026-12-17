using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public static class PaymentStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Cancelled = "Cancelled";
    public const string Failed = "Failed";
}

public class Payment : BaseEntity, IAggregateRoot
{
    private readonly List<Refund> _refunds = new();

    private Payment() { }

    public Payment(int orderId, string buyerId, decimal amount, string currency)
    {
        OrderId = orderId;
        BuyerId = buyerId;
        Amount = amount;
        Currency = currency;
        Status = PaymentStatuses.AwaitingPayment;
        RefundedAmount = 0m;
        InvoiceId = $"ESHOP-{orderId}-{Guid.NewGuid():N}";
    }

    public int OrderId { get; private set; }
    public string BuyerId { get; private set; } = string.Empty;
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public string InvoiceId { get; private set; } = string.Empty;
    public string Status { get; private set; } = PaymentStatuses.AwaitingPayment;

    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public DateTimeOffset? LastAuthorizedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public int PayAttempt { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    public DateTimeOffset? CancelledAt { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public string? LastError { get; private set; }

    public IReadOnlyCollection<Refund> Refunds => _refunds.AsReadOnly();

    public int BeginPayAttempt()
    {
        PayAttempt++;
        LastError = null;
        return PayAttempt;
    }

    public void SetPayPalOrderId(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
    }

    public void MarkAuthorized(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        DateTimeOffset? authorizedAt,
        DateTimeOffset now)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = authorizedAt ?? now;
        LastAuthorizedAt = authorizedAt ?? now;
        Status = PaymentStatuses.Authorized;
        LastError = null;
    }

    public void UpdateAfterReauthorize(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(authorizationId))
        {
            AuthorizationId = authorizationId;
        }

        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        LastAuthorizedAt = now;
        Status = PaymentStatuses.Authorized;
        LastError = null;
    }

    public void MarkCaptured(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        string currency,
        decimal? paypalFee,
        decimal? netAmount,
        DateTimeOffset capturedAt)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        Currency = currency;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        CapturedAt = capturedAt;
        AuthorizationStatus = "CAPTURED";
        Status = PaymentStatuses.Captured;
        LastError = null;
    }

    public void MarkCancelled(DateTimeOffset now)
    {
        Status = PaymentStatuses.Cancelled;
        AuthorizationStatus = "VOIDED";
        CancelledAt = now;
        LastError = null;
    }

    public void SetLastError(string? error)
    {
        LastError = error;
    }

    public void RecordRefund(Refund refund)
    {
        _refunds.Add(refund);
        RefundedAmount = decimal.Round(RefundedAmount + refund.Amount, 2, MidpointRounding.AwayFromZero);
        if (CapturedAmount.HasValue &&
            decimal.Round(RefundedAmount, 2, MidpointRounding.AwayFromZero) >=
            decimal.Round(CapturedAmount.Value, 2, MidpointRounding.AwayFromZero))
        {
            Status = PaymentStatuses.Refunded;
        }
        else
        {
            Status = PaymentStatuses.PartiallyRefunded;
        }
    }
}
