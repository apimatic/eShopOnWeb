using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class Payment : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private Payment() { }

    public Payment(int orderId)
    {
        OrderId = orderId;
        Status = PaymentStatuses.AwaitingPayment;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
        Refunds = new List<PaymentRefund>();
    }

    public int OrderId { get; private set; }
    public string Status { get; private set; } = PaymentStatuses.AwaitingPayment;
    public string? PayPalOrderId { get; private set; }
    public string? PayPalInvoiceId { get; private set; }
    public string? PayPalCustomId { get; private set; }
    public string? PaymentMethodType { get; private set; }
    public string? SavedPaymentMethodId { get; private set; }

    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public decimal? AuthorizationAmount { get; private set; }
    public string? AuthorizationCurrency { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public string? CapturedCurrency { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    public string? LastError { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public List<PaymentRefund> Refunds { get; private set; } = new List<PaymentRefund>();

    public void SetPayPalOrder(string payPalOrderId, string invoiceId, string customId, string? paymentMethodType, string? savedPaymentMethodId)
    {
        PayPalOrderId = payPalOrderId;
        PayPalInvoiceId = invoiceId;
        PayPalCustomId = customId;
        PaymentMethodType = paymentMethodType;
        SavedPaymentMethodId = savedPaymentMethodId;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetAuthorized(string authorizationId, string? authorizationStatus, decimal amount, string currency, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationAmount = amount;
        AuthorizationCurrency = currency;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = DateTimeOffset.UtcNow;
        Status = PaymentStatuses.Authorized;
        LastError = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void UpdateAuthorizationStatus(string? authorizationStatus, DateTimeOffset? expiresAt)
    {
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }
        if (expiresAt.HasValue)
        {
            AuthorizationExpiresAt = expiresAt;
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetReauthorized(string authorizationId, string? authorizationStatus, decimal amount, string currency, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationAmount = amount;
        AuthorizationCurrency = currency;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = DateTimeOffset.UtcNow;
        Status = PaymentStatuses.Authorized;
        LastError = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetCaptured(string captureId, string? captureStatus, decimal capturedAmount, string currency, decimal? paypalFee, decimal? netAmount)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        CapturedCurrency = currency;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        CapturedAt = DateTimeOffset.UtcNow;
        Status = PaymentStatuses.Captured;
        LastError = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetVoided(string? authorizationStatus = "VOIDED")
    {
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }
        Status = PaymentStatuses.Voided;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetCancelledWithoutPayment()
    {
        Status = PaymentStatuses.Cancelled;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetFailed(string error)
    {
        LastError = error;
        Status = PaymentStatuses.Failed;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetRefundStatus(decimal totalRefunded, decimal capturedAmount)
    {
        if (capturedAmount > 0 && totalRefunded >= capturedAmount)
        {
            Status = PaymentStatuses.Refunded;
        }
        else
        {
            Status = PaymentStatuses.PartiallyRefunded;
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
