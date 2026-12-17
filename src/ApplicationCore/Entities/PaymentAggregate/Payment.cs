using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class Payment : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private Payment() { }

    private Payment(int orderId, decimal amount, string currency)
    {
        OrderId = orderId;
        Amount = amount;
        Currency = currency;
        Status = PaymentStatus.AwaitingPayment;
    }

    public static Payment CreateAwaiting(int orderId, decimal amount, string currency)
    {
        Guard.Against.NegativeOrZero(amount, nameof(amount));
        Guard.Against.NullOrWhiteSpace(currency, nameof(currency));
        return new Payment(orderId, amount, currency);
    }

    public int OrderId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public PaymentStatus Status { get; private set; }

    public string? PayPalOrderId { get; private set; }
    public string? PayPalInvoiceId { get; private set; }
    public string? PayPalCustomId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public string? FailureMessage { get; private set; }

    public void MarkAuthorized(string payPalOrderId, string authorizationId, string authorizationStatus,
        DateTimeOffset? expiresAt, DateTimeOffset authorizedAt, string? payPalInvoiceId = null,
        string? payPalCustomId = null)
    {
        Guard.Against.NullOrWhiteSpace(payPalOrderId, nameof(payPalOrderId));
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));

        PayPalOrderId = payPalOrderId;
        if (!string.IsNullOrWhiteSpace(payPalInvoiceId))
        {
            PayPalInvoiceId = payPalInvoiceId;
        }
        if (!string.IsNullOrWhiteSpace(payPalCustomId))
        {
            PayPalCustomId = payPalCustomId;
        }
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = authorizedAt;
        Status = PaymentStatus.Authorized;
        FailureMessage = null;
    }

    public void UpdateAuthorization(string authorizationId, string authorizationStatus,
        DateTimeOffset? expiresAt, DateTimeOffset authorizedAt)
    {
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));

        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = authorizedAt;
    }

    public void MarkCaptured(string captureId, string captureStatus, decimal capturedAmount,
        decimal? payPalFee, decimal? netAmount, DateTimeOffset capturedAt)
    {
        Guard.Against.NullOrWhiteSpace(captureId, nameof(captureId));

        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        CapturedAt = capturedAt;
        AuthorizationStatus = "CAPTURED";
        Status = PaymentStatus.Captured;
        FailureMessage = null;
    }

    public void MarkCancelled(DateTimeOffset cancelledAt)
    {
        CancelledAt = cancelledAt;
        if (!string.IsNullOrWhiteSpace(AuthorizationStatus))
        {
            AuthorizationStatus = "VOIDED";
        }
        Status = PaymentStatus.Cancelled;
    }

    public void ApplyRefund(decimal amount, DateTimeOffset refundedAt)
    {
        Guard.Against.NegativeOrZero(amount, nameof(amount));

        var captured = CapturedAmount ?? Amount;
        var newRefundedTotal = RefundedAmount + amount;
        if (newRefundedTotal > captured + 0.0001m)
        {
            throw new InvalidOperationException("Refund amount exceeds the captured amount.");
        }

        RefundedAmount = Math.Round(newRefundedTotal, 2, MidpointRounding.AwayFromZero);
        if (RefundedAmount >= captured - 0.0001m)
        {
            RefundedAmount = captured;
            Status = PaymentStatus.Refunded;
        }
        else
        {
            Status = PaymentStatus.PartiallyRefunded;
        }
    }

    public void MarkFailed(string message)
    {
        FailureMessage = message;
        Status = PaymentStatus.Failed;
    }
}
