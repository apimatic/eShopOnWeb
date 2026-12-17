using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class OrderPayment : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private OrderPayment() { }

    public OrderPayment(int orderId, decimal amount, string currency)
    {
        OrderId = orderId;
        Amount = amount;
        Currency = currency;
        Status = PaymentStatuses.Unpaid;
    }

    public int OrderId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string Status { get; private set; }

    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    public int? PaymentMethodId { get; private set; }

    private readonly List<PaymentRefund> _refunds = new();
    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public void SetPayPalOrderId(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
    }

    public void ClearPayPalOrderId()
    {
        PayPalOrderId = null;
    }

    public void SetAuthorization(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        decimal authorizedAmount,
        DateTimeOffset createdAt,
        DateTimeOffset? expiresAt,
        int? paymentMethodId)
    {
        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = createdAt;
        AuthorizationExpiresAt = expiresAt;
        Amount = authorizedAmount;
        PaymentMethodId = paymentMethodId;
        Status = PaymentStatuses.Authorized;
    }

    public void SetReauthorization(
        string authorizationId,
        string authorizationStatus,
        decimal authorizedAmount,
        DateTimeOffset createdAt,
        DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = createdAt;
        AuthorizationExpiresAt = expiresAt;
        Amount = authorizedAmount;
    }

    public void SetCapture(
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
        Status = PaymentStatuses.Captured;
    }

    public void MarkVoided(string authorizationStatus)
    {
        AuthorizationStatus = authorizationStatus;
        Status = PaymentStatuses.Voided;
    }

    public void MarkPartiallyRefunded()
    {
        Status = PaymentStatuses.PartiallyRefunded;
    }

    public void MarkRefunded()
    {
        Status = PaymentStatuses.Refunded;
    }

    public decimal RefundedAmount()
    {
        return _refunds
            .Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.Amount);
    }

    public PaymentRefund AddRefund(
        string payPalRefundId,
        decimal amount,
        string currency,
        string status,
        string idempotencyKey,
        string? noteToPayer,
        DateTimeOffset createdAt)
    {
        var refund = new PaymentRefund(Id, payPalRefundId, amount, currency, status, idempotencyKey, noteToPayer, createdAt);
        _refunds.Add(refund);
        return refund;
    }

    public PaymentRefund? FindRefundByIdempotencyKey(string idempotencyKey)
    {
        return _refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
    }
}
