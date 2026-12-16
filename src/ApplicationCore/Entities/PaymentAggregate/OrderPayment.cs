using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class OrderPayment : BaseEntity, IAggregateRoot
{
    private readonly List<PaymentRefund> _refunds = new();

    #pragma warning disable CS8618 // Required by Entity Framework
    private OrderPayment() { }

    public OrderPayment(
        int orderId,
        string currency,
        decimal authorizedAmount,
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationExpiresAt,
        DateTimeOffset authorizationCreatedAt,
        string? paymentMethodReference,
        string invoiceId,
        string customId)
    {
        OrderId = orderId;
        Currency = currency;
        AuthorizedAmount = authorizedAmount;
        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
        AuthorizationCreatedAt = authorizationCreatedAt;
        PaymentMethodReference = paymentMethodReference;
        InvoiceId = invoiceId;
        CustomId = customId;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public int OrderId { get; private set; }
    public string Currency { get; private set; }
    public string InvoiceId { get; private set; }
    public string CustomId { get; private set; }
    public string PayPalOrderId { get; private set; }
    public string AuthorizationId { get; private set; }
    public string AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset AuthorizationCreatedAt { get; private set; }
    public decimal AuthorizedAmount { get; private set; }
    public string? PaymentMethodReference { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal CapturedAmount { get; private set; }
    public decimal PayPalFee { get; private set; }
    public decimal NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    public string? VoidStatus { get; private set; }
    public DateTimeOffset? VoidedAt { get; private set; }

    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public bool IsAuthorizationExpired(DateTimeOffset now)
    {
        return AuthorizationExpiresAt.HasValue && now >= AuthorizationExpiresAt.Value;
    }

    public bool IsBeyondHonorPeriod(DateTimeOffset now)
    {
        return now >= AuthorizationCreatedAt.AddDays(3);
    }

    public void UpdateAuthorization(
        string? payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationExpiresAt,
        DateTimeOffset authorizationCreatedAt)
    {
        if (!string.IsNullOrWhiteSpace(payPalOrderId))
        {
            PayPalOrderId = payPalOrderId;
        }

        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
        AuthorizationCreatedAt = authorizationCreatedAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkCaptured(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal payPalFee,
        decimal netAmount,
        DateTimeOffset capturedAt)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        CapturedAt = capturedAt;
        AuthorizationStatus = "CAPTURED";
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkVoided(string voidStatus)
    {
        VoidStatus = voidStatus;
        VoidedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void AddRefund(PaymentRefund refund)
    {
        _refunds.Add(refund);
        RefundedAmount += refund.Amount;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void UpdateRefundState(string captureStatus)
    {
        if (!string.IsNullOrWhiteSpace(captureStatus))
        {
            CaptureStatus = captureStatus;
        }

        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
