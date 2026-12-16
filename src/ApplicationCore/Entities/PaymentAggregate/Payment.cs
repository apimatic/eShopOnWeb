using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class Payment : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618
    private Payment() { }
    #pragma warning restore CS8618

    public Payment(int orderId, string buyerId, string currency, decimal amount)
    {
        OrderId = orderId;
        BuyerId = buyerId;
        Currency = currency;
        Amount = amount;
        Provider = PaymentProviders.PayPal;
        Status = PaymentStatuses.AwaitingPayment;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string BuyerId { get; private set; }
    public string Provider { get; private set; }
    public string Currency { get; private set; }
    public decimal Amount { get; private set; }
    public string Status { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? PayPalCaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public string? FailureMessage { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void MarkAuthorized(string payPalOrderId, string authorizationId, string? authorizationStatus, DateTimeOffset? expiresAt)
    {
        PayPalOrderId = payPalOrderId;
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        Status = PaymentStatuses.Authorized;
        FailureMessage = null;
        Touch();
    }

    public void MarkReauthorized(string authorizationId, string? authorizationStatus, DateTimeOffset? expiresAt)
    {
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        Touch();
    }

    public void MarkCaptured(string captureId, string? captureStatus, decimal capturedAmount, decimal fee, decimal netAmount, DateTimeOffset? capturedAt)
    {
        PayPalCaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = fee;
        NetAmount = netAmount;
        CapturedAt = capturedAt ?? DateTimeOffset.UtcNow;
        AuthorizationStatus = "CAPTURED";
        Status = PaymentStatuses.Captured;
        FailureMessage = null;
        Touch();
    }

    public void MarkVoided()
    {
        AuthorizationStatus = "VOIDED";
        Status = PaymentStatuses.Voided;
        FailureMessage = null;
        Touch();
    }

    public void AddRefund(decimal amount)
    {
        RefundedAmount += amount;
        if (CapturedAmount.HasValue && CapturedAmount.Value > 0 && RefundedAmount >= CapturedAmount.Value)
        {
            Status = PaymentStatuses.Refunded;
        }
        else
        {
            Status = PaymentStatuses.PartiallyRefunded;
        }
        Touch();
    }

    public void RecordFailure(string message)
    {
        FailureMessage = message;
        Touch();
    }

    public decimal RemainingRefundableAmount()
    {
        var captured = CapturedAmount ?? 0m;
        return Math.Max(0m, captured - RefundedAmount);
    }

    private void Touch()
    {
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
