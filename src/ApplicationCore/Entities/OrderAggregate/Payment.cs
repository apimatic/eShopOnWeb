using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class Payment : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private Payment() { }

    public Payment(int orderId, string currency, decimal amount)
    {
        OrderId = orderId;
        Currency = currency;
        Amount = amount;
        PaymentReference = $"ESHOP-ORDER-{orderId}-{Guid.NewGuid():N}";
        Status = PaymentStatus.AwaitingPayment;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public int OrderId { get; private set; }
    public string PaymentReference { get; private set; }
    public string Currency { get; private set; }
    public decimal Amount { get; private set; }
    public PaymentStatus Status { get; private set; }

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

    public string? CardBrand { get; private set; }
    public string? CardLast4 { get; private set; }
    public int? SavedPaymentMethodId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private readonly List<Refund> _refunds = new();
    public IReadOnlyCollection<Refund> Refunds => _refunds.AsReadOnly();

    public void SetPayPalOrder(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
        Touch();
    }

    public void RecordAuthorization(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationCreatedAt,
        DateTimeOffset? authorizationExpiresAt,
        string? cardBrand,
        string? cardLast4,
        int? savedPaymentMethodId)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = authorizationCreatedAt ?? DateTimeOffset.UtcNow;
        AuthorizationExpiresAt = authorizationExpiresAt;
        CardBrand = cardBrand;
        CardLast4 = cardLast4;
        SavedPaymentMethodId = savedPaymentMethodId;
        Status = PaymentStatus.Authorized;
        Touch();
    }

    public void UpdateAuthorization(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationCreatedAt,
        DateTimeOffset? authorizationExpiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        if (authorizationCreatedAt.HasValue)
        {
            AuthorizationCreatedAt = authorizationCreatedAt;
        }
        AuthorizationExpiresAt = authorizationExpiresAt;
        Touch();
    }

    public void RecordCapture(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal paypalFee,
        decimal netAmount,
        DateTimeOffset capturedAt)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        CapturedAt = capturedAt;
        AuthorizationStatus = "CAPTURED";
        Status = PaymentStatus.Captured;
        Touch();
    }

    public void RecordVoid()
    {
        AuthorizationStatus = "VOIDED";
        Status = PaymentStatus.Voided;
        Touch();
    }

    public void RecordCancelledBeforePayment()
    {
        Status = PaymentStatus.Voided;
        Touch();
    }

    public void RecordRefund(Refund refund)
    {
        if (!_refunds.Any(r => r.Id == refund.Id && refund.Id != 0))
        {
            _refunds.Add(refund);
        }

        var totalRefunded = TotalRefunded();
        if (CapturedAmount.HasValue && totalRefunded >= CapturedAmount.Value)
        {
            Status = PaymentStatus.Refunded;
        }
        else if (totalRefunded > 0)
        {
            Status = PaymentStatus.PartiallyRefunded;
        }

        Touch();
    }

    public decimal TotalRefunded()
    {
        return _refunds
            .Where(r => r.Status != "FAILED" && r.Status != "CANCELLED")
            .Sum(r => r.Amount);
    }

    public decimal RemainingRefundable()
    {
        var captured = CapturedAmount ?? 0m;
        var remaining = captured - TotalRefunded();
        return remaining < 0m ? 0m : remaining;
    }

    private void Touch()
    {
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
