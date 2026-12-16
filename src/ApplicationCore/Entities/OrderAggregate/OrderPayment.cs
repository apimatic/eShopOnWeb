using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum OrderPaymentStatus
{
    Pending,
    Authorized,
    Captured,
    PartiallyRefunded,
    Refunded,
    Cancelled,
    Failed
}

public class OrderPayment : BaseEntity, IAggregateRoot
{
    private readonly List<PaymentRefund> _refunds = new();

    #pragma warning disable CS8618 // Required by Entity Framework
    private OrderPayment() { }

    public OrderPayment(int orderId, decimal amount, string currency)
    {
        OrderId = orderId;
        Amount = amount;
        Currency = currency;
        Status = OrderPaymentStatus.Pending;
        Provider = "PayPal";
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public int OrderId { get; private set; }
    public string Provider { get; private set; } = "PayPal";
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public OrderPaymentStatus Status { get; private set; }
    public string? ProviderOrderId { get; private set; }
    public string? InvoiceId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public decimal? AuthorizedAmount { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public int? PaymentMethodId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public void MarkAuthorized(
        string providerOrderId,
        string invoiceId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        decimal authorizedAmount,
        int? paymentMethodId)
    {
        ProviderOrderId = providerOrderId;
        InvoiceId = invoiceId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAmount = authorizedAmount;
        PaymentMethodId = paymentMethodId;
        Status = OrderPaymentStatus.Authorized;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void UpdateAuthorization(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        decimal? authorizedAmount)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        if (authorizedAmount.HasValue)
        {
            AuthorizedAmount = authorizedAmount;
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkCapture(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal? paypalFee,
        decimal? netAmount,
        DateTimeOffset capturedAt)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        CapturedAt = capturedAt;
        if (!string.IsNullOrWhiteSpace(AuthorizationId))
        {
            AuthorizationStatus = "CAPTURED";
        }
        if (Status != OrderPaymentStatus.Refunded && Status != OrderPaymentStatus.PartiallyRefunded)
        {
            Status = OrderPaymentStatus.Captured;
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public PaymentRefund AddRefund(
        string providerRefundId,
        string idempotencyKey,
        decimal amount,
        string currency,
        string status,
        string? note)
    {
        var refund = new PaymentRefund(Id, providerRefundId, idempotencyKey, amount, currency, status, note);
        _refunds.Add(refund);
        RefundedAmount += amount;
        var captured = CapturedAmount ?? Amount;
        Status = RefundedAmount >= captured
            ? OrderPaymentStatus.Refunded
            : OrderPaymentStatus.PartiallyRefunded;
        CaptureStatus = Status == OrderPaymentStatus.Refunded ? "REFUNDED" : "PARTIALLY_REFUNDED";
        UpdatedAt = DateTimeOffset.UtcNow;
        return refund;
    }

    public void MarkCancelled(string? authorizationStatus)
    {
        Status = OrderPaymentStatus.Cancelled;
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
