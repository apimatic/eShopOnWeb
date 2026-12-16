using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRecord
{
    public int OrderId { get; private set; }
    public string ProviderReference { get; private set; } = string.Empty;
    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal Amount { get; private set; }
    public decimal CapturedAmount { get; private set; }
    public decimal? FeeAmount { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public string Status { get; private set; } = "AwaitingPayment";
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; private set; } = DateTimeOffset.UtcNow;

    private PaymentRecord() { }

    public PaymentRecord(int orderId, string currency, decimal amount)
    {
        OrderId = orderId;
        Currency = currency;
        Amount = amount;
        ProviderReference = $"ESHOP-{orderId}-{Guid.NewGuid():N}";
    }

    public void SetAuthorization(string? paypalOrderId, string authorizationId, string? status, DateTimeOffset? expiresAt)
    {
        PayPalOrderId = paypalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = status;
        AuthorizationExpiresAt = expiresAt;
        Status = "Authorized";
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void UpdateAuthorization(string authorizationId, string? status, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = status;
        AuthorizationExpiresAt = expiresAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetCapture(string captureId, string? status, decimal capturedAmount, decimal? feeAmount, decimal? netAmount)
    {
        CaptureId = captureId;
        CaptureStatus = status;
        CapturedAmount = capturedAmount;
        FeeAmount = feeAmount;
        NetAmount = netAmount;
        Status = "Captured";
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetAuthorizationStatus(string? status)
    {
        AuthorizationStatus = status;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkCancelled(string? authorizationStatus)
    {
        AuthorizationStatus = authorizationStatus ?? "VOIDED";
        Status = "Cancelled";
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordRefund(decimal amount, string? refundStatus)
    {
        RefundedAmount += amount;
        CaptureStatus = RefundedAmount >= CapturedAmount ? "REFUNDED" : "PARTIALLY_REFUNDED";
        Status = RefundedAmount >= CapturedAmount ? "Refunded" : "PartiallyRefunded";
        if (refundStatus is not null)
        {
            UpdatedAt = DateTimeOffset.UtcNow;
        }
    }
}
