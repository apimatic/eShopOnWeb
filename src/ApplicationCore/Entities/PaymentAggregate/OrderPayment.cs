using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public enum OrderPaymentStatus
{
    AwaitingPayment,
    Authorized,
    Captured,
    Cancelled,
    PartiallyRefunded,
    Refunded
}

public class OrderPayment : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private OrderPayment() { }

    public OrderPayment(int orderId, string provider, string currency, decimal amount)
    {
        OrderId = orderId;
        Provider = provider;
        Currency = currency;
        Amount = amount;
        Status = OrderPaymentStatus.AwaitingPayment;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string Provider { get; private set; }
    public string Currency { get; private set; }
    public decimal Amount { get; private set; }
    public OrderPaymentStatus Status { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public System.Collections.Generic.List<PaymentRefund> Refunds { get; private set; } = new();

    public void SetAuthorization(string paypalOrderId, string authorizationId, string authorizationStatus, DateTimeOffset? expiresAt, decimal amount, string currency)
    {
        PayPalOrderId = paypalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        Amount = amount;
        Currency = currency;
        Status = OrderPaymentStatus.Authorized;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetAuthorizationStatus(string authorizationStatus, DateTimeOffset? expiresAt = null)
    {
        AuthorizationStatus = authorizationStatus;
        if (expiresAt.HasValue)
        {
            AuthorizationExpiresAt = expiresAt;
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void UpdateAuthorization(string authorizationId, string authorizationStatus, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetCapture(string captureId, string captureStatus, decimal capturedAmount, decimal? paypalFee, decimal? netAmount)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        Status = OrderPaymentStatus.Captured;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetCaptureStatus(string captureStatus)
    {
        CaptureStatus = captureStatus;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkCancelled(string? authorizationStatus = null)
    {
        if (!string.IsNullOrEmpty(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }
        Status = OrderPaymentStatus.Cancelled;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void AddRefund(PaymentRefund refund)
    {
        Refunds.Add(refund);
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RefreshRefundStatus()
    {
        var refunded = 0m;
        foreach (var refund in Refunds)
        {
            if (!string.Equals(refund.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(refund.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                refunded += refund.Amount;
            }
        }

        var captured = CapturedAmount ?? 0m;
        if (captured > 0m && refunded >= captured)
        {
            Status = OrderPaymentStatus.Refunded;
            CaptureStatus = "REFUNDED";
        }
        else if (refunded > 0m)
        {
            Status = OrderPaymentStatus.PartiallyRefunded;
            CaptureStatus = "PARTIALLY_REFUNDED";
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
