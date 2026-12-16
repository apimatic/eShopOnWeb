using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRecord : BaseEntity
{
    private PaymentRecord() { }

    public PaymentRecord(int orderId, string buyerId, string currency)
    {
        OrderId = orderId;
        BuyerId = buyerId;
        Currency = currency;
        InvoiceId = $"ESW-{orderId}-{Guid.NewGuid():N}";
    }

    public int OrderId { get; private set; }
    public string BuyerId { get; private set; } = string.Empty;
    public string Currency { get; private set; } = string.Empty;
    public string InvoiceId { get; private set; } = string.Empty;
    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public string Status { get; private set; } = "AwaitingPayment";
    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; private set; } = DateTimeOffset.UtcNow;

    public void SetPayPalOrder(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetAuthorization(string authorizationId, string? status, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = status;
        AuthorizationExpiresAt = expiresAt;
        Status = "Authorized";
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetCapture(string captureId, string? status, decimal amount, decimal fee, decimal net)
    {
        CaptureId = captureId;
        CaptureStatus = status;
        CapturedAmount = amount;
        PayPalFee = fee;
        NetAmount = net;
        Status = "Captured";
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetVoided(string? status)
    {
        AuthorizationStatus = status ?? "VOIDED";
        Status = "Cancelled";
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetRefunded(decimal amount)
    {
        RefundedAmount += amount;
        if (CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value)
        {
            Status = "Refunded";
        }
        else
        {
            Status = "PartiallyRefunded";
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetAuthorizationRenewed(string authorizationId, string? status, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = status;
        AuthorizationExpiresAt = expiresAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
