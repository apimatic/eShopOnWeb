using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class OrderPayment : BaseEntity, IAggregateRoot
{
    private OrderPayment() { }

    public OrderPayment(int orderId, string currency)
    {
        OrderId = orderId;
        Currency = currency;
        Status = PaymentStatus.AwaitingPayment;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public PaymentStatus Status { get; private set; } = PaymentStatus.AwaitingPayment;

    public string? PayPalOrderId { get; private set; }
    public string? CustomId { get; private set; }
    public string? InvoiceId { get; private set; }

    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public decimal? AuthorizedAmount { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }

    public int? SavedPaymentMethodId { get; private set; }
    public string? CardBrand { get; private set; }
    public string? CardLast4 { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void SetPayPalOrder(string payPalOrderId, string customId, string invoiceId)
    {
        PayPalOrderId = payPalOrderId;
        CustomId = customId;
        InvoiceId = invoiceId;
        Touch();
    }

    public void MarkAuthorized(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? createdAt,
        DateTimeOffset? expiresAt,
        decimal authorizedAmount,
        string? cardBrand,
        string? cardLast4,
        int? savedPaymentMethodId)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = createdAt ?? DateTimeOffset.UtcNow;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAmount = authorizedAmount;
        CardBrand = cardBrand;
        CardLast4 = cardLast4;
        SavedPaymentMethodId = savedPaymentMethodId;
        Status = PaymentStatus.Authorized;
        Touch();
    }

    public void UpdateAuthorization(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? createdAt,
        DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        if (createdAt.HasValue) AuthorizationCreatedAt = createdAt;
        if (expiresAt.HasValue) AuthorizationExpiresAt = expiresAt;
        Touch();
    }

    public void MarkAuthorizationVoided()
    {
        AuthorizationStatus = "VOIDED";
        Status = PaymentStatus.Cancelled;
        Touch();
    }

    public void MarkCancelledWithoutPayment()
    {
        Status = PaymentStatus.Cancelled;
        Touch();
    }

    public void MarkCaptured(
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
        Status = PaymentStatus.Captured;
        Touch();
    }

    public void RecordCapture(
        string captureId,
        string captureStatus,
        decimal? capturedAmount,
        decimal? paypalFee,
        decimal? netAmount)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        if (capturedAmount.HasValue) CapturedAmount = capturedAmount;
        if (paypalFee.HasValue) PayPalFee = paypalFee;
        if (netAmount.HasValue) NetAmount = netAmount;
        if (captureStatus == "COMPLETED")
        {
            Status = PaymentStatus.Captured;
        }
        Touch();
    }

    public void UpdateCaptureStatus(string captureStatus)
    {
        CaptureStatus = captureStatus;
        if (captureStatus == "PARTIALLY_REFUNDED")
        {
            Status = PaymentStatus.PartiallyRefunded;
        }
        else if (captureStatus == "REFUNDED")
        {
            Status = PaymentStatus.Refunded;
        }
        Touch();
    }

    public void UpdateRefundedAmount(decimal refundedAmount)
    {
        RefundedAmount = refundedAmount;
        if (CapturedAmount.HasValue && CapturedAmount.Value > 0 && refundedAmount >= CapturedAmount.Value)
        {
            Status = PaymentStatus.Refunded;
        }
        else if (refundedAmount > 0)
        {
            Status = PaymentStatus.PartiallyRefunded;
        }
        Touch();
    }

    private void Touch()
    {
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
