using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class OrderPayment : BaseEntity, IAggregateRoot
{
    private OrderPayment() { }

    public OrderPayment(int orderId, string buyerId, string currency, decimal amount)
    {
        OrderId = orderId;
        BuyerId = buyerId;
        Currency = currency;
        Amount = amount;
        Status = PaymentStatus.AwaitingPayment;
        PaymentKey = Guid.NewGuid().ToString("N");
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string BuyerId { get; private set; }
    public string PaymentKey { get; private set; }
    public PaymentStatus Status { get; private set; }
    public string Currency { get; private set; }
    public decimal Amount { get; private set; }

    public string? PayPalOrderId { get; private set; }
    public string? InvoiceId { get; private set; }
    public string? CustomId { get; private set; }

    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public decimal? AuthorizedAmount { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }

    public int? PaymentMethodId { get; private set; }
    public string? PaymentMethodBrand { get; private set; }
    public string? PaymentMethodLast4 { get; private set; }

    public int Attempt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public ICollection<PaymentRefund> Refunds { get; private set; } = new List<PaymentRefund>();

    public void BeginAttempt()
    {
        Attempt++;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void SetPayPalOrder(string payPalOrderId, string invoiceId, string customId)
    {
        PayPalOrderId = payPalOrderId;
        InvoiceId = invoiceId;
        CustomId = customId;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void ClearPayPalOrder()
    {
        PayPalOrderId = null;
        InvoiceId = null;
        CustomId = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordAuthorization(string authorizationId, string status, DateTimeOffset? expiresAt, decimal amount)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = status;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAmount = amount;
        Status = PaymentStatus.Authorized;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordReauthorization(string authorizationId, string status, DateTimeOffset? expiresAt, decimal amount)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = status;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAmount = amount;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordCapture(string captureId, string status, decimal capturedAmount, decimal? fee, decimal? net)
    {
        CaptureId = captureId;
        CaptureStatus = status;
        CapturedAmount = capturedAmount;
        PayPalFee = fee;
        NetAmount = net;
        AuthorizationStatus = "CAPTURED";
        Status = PaymentStatus.Captured;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordVoid(string status)
    {
        AuthorizationStatus = status;
        Status = PaymentStatus.Voided;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordPaymentMethod(int? paymentMethodId, string? brand, string? last4)
    {
        PaymentMethodId = paymentMethodId;
        PaymentMethodBrand = brand;
        PaymentMethodLast4 = last4;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordRefunded(decimal refundedTotal)
    {
        RefundedAmount = refundedTotal;
        if (CapturedAmount.HasValue && refundedTotal >= CapturedAmount.Value)
        {
            Status = PaymentStatus.Refunded;
        }
        else if (refundedTotal > 0)
        {
            Status = PaymentStatus.PartiallyRefunded;
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkFailed()
    {
        Status = PaymentStatus.Failed;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Touch()
    {
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
