using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public enum PaymentStatus
{
    AwaitingPayment = 0,
    Authorized = 1,
    Captured = 2,
    Cancelled = 3,
    PartiallyRefunded = 4,
    Refunded = 5,
    Failed = 6
}

public class Payment : BaseEntity, IAggregateRoot
{
    private readonly List<PaymentRefund> _refunds = new();

#pragma warning disable CS8618 // Required by Entity Framework
    private Payment() { }
#pragma warning restore CS8618

    public Payment(int orderId, string currency)
    {
        OrderId = orderId;
        Currency = currency;
        Status = PaymentStatus.AwaitingPayment;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public PaymentStatus Status { get; private set; }
    public string Currency { get; private set; }
    public string? ReferenceId { get; private set; }
    public string? ProviderOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal AuthorizedAmount { get; private set; }
    public decimal CapturedAmount { get; private set; }
    public decimal PayPalFee { get; private set; }
    public decimal NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public void RecordAuthorization(
        string referenceId,
        string providerOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        DateTimeOffset? authorizedAt,
        decimal authorizedAmount,
        string currency)
    {
        ReferenceId = referenceId;
        ProviderOrderId = providerOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = authorizedAt ?? DateTimeOffset.UtcNow;
        AuthorizedAmount = authorizedAmount;
        Currency = currency;
        Status = PaymentStatus.Authorized;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordReauthorization(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        DateTimeOffset? authorizedAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = authorizedAt ?? DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordAuthorizationStatus(string authorizationStatus, DateTimeOffset? expiresAt)
    {
        AuthorizationStatus = authorizationStatus;
        if (expiresAt.HasValue)
        {
            AuthorizationExpiresAt = expiresAt;
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordCapture(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal payPalFee,
        decimal netAmount)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        AuthorizationStatus = "CAPTURED";
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        Status = PaymentStatus.Captured;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordVoid(string? authorizationStatus = "VOIDED")
    {
        AuthorizationStatus = authorizationStatus ?? "VOIDED";
        Status = PaymentStatus.Cancelled;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordRefund(PaymentRefund refund)
    {
        _refunds.Add(refund);
        RefundedAmount += refund.Amount;
        CaptureStatus = RefundedAmount >= CapturedAmount ? "REFUNDED" : "PARTIALLY_REFUNDED";
        Status = RefundedAmount >= CapturedAmount
            ? PaymentStatus.Refunded
            : PaymentStatus.PartiallyRefunded;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public PaymentRefund? FindRefundByKey(string idempotencyKey)
        => _refunds.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);

    public void MarkFailed()
    {
        Status = PaymentStatus.Failed;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

