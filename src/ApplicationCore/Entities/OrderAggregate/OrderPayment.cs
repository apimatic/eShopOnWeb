using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class OrderPayment : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private OrderPayment() { }

    public OrderPayment(int orderId, string currency)
    {
        OrderId = orderId;
        Currency = currency;
        Status = PaymentStatus.AwaitingPayment;
    }

    public int OrderId { get; private set; }
    public Order Order { get; private set; }
    public string Currency { get; private set; }
    public PaymentStatus Status { get; private set; } = PaymentStatus.AwaitingPayment;

    public string? PayPalOrderId { get; private set; }
    public string? InvoiceId { get; private set; }
    public string? CustomId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public decimal? AuthorizedAmount { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    public DateTimeOffset? VoidedAt { get; private set; }

    private readonly List<PaymentRefund> _refunds = new();
    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public void SetPayPalMetadata(string invoiceId, string customId)
    {
        InvoiceId = invoiceId;
        CustomId = customId;
    }

    public void SetPayPalOrder(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
    }

    public void MarkAuthorized(string authorizationId, string authorizationStatus, DateTimeOffset? expiresAt, decimal authorizedAmount, DateTimeOffset? authorizedAt = null)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAmount = authorizedAmount;
        AuthorizedAt = authorizedAt ?? DateTimeOffset.UtcNow;
        Status = PaymentStatus.Authorized;
    }

    public void UpdateAuthorization(string authorizationId, string authorizationStatus, DateTimeOffset? expiresAt, decimal? authorizedAmount = null)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        if (authorizedAmount.HasValue)
        {
            AuthorizedAmount = authorizedAmount;
        }
    }

    public void MarkCaptured(string captureId, string captureStatus, decimal capturedAmount, decimal? payPalFee, decimal? netAmount, DateTimeOffset? capturedAt = null)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        CapturedAt = capturedAt ?? DateTimeOffset.UtcNow;
        Status = PaymentStatus.Captured;
    }

    public void MarkVoided(string? authorizationStatus = null)
    {
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }
        else
        {
            AuthorizationStatus = "VOIDED";
        }
        VoidedAt = DateTimeOffset.UtcNow;
        Status = PaymentStatus.Voided;
    }

    public void AddRefund(PaymentRefund refund)
    {
        _refunds.Add(refund);
    }

    public void MarkRefunded(bool fullyRefunded)
    {
        Status = fullyRefunded ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        CaptureStatus = fullyRefunded ? "REFUNDED" : "PARTIALLY_REFUNDED";
    }
}
