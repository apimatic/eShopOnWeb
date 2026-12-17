using System;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class OrderPayment : BaseEntity, IAggregateRoot
{
#pragma warning disable CS8618
    private OrderPayment() { }
#pragma warning restore CS8618

    public OrderPayment(int orderId, string buyerId, string currency, decimal amount)
    {
        OrderId = orderId;
        BuyerId = buyerId;
        Currency = currency;
        Amount = amount;
        InvoiceId = $"eshop-{orderId}-{Guid.NewGuid():N}";
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public int OrderId { get; private set; }
    public string BuyerId { get; private set; }
    public string Currency { get; private set; }
    public decimal Amount { get; private set; }
    public string InvoiceId { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public string? AuthorizationExpirationTime { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public string? CardBrand { get; private set; }
    public string? CardLast4 { get; private set; }
    public int? SavedPaymentMethodId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void SetPayPalOrder(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
        Touch();
    }

    public void SetCard(string? brand, string? last4, int? savedPaymentMethodId)
    {
        CardBrand = brand;
        CardLast4 = last4;
        SavedPaymentMethodId = savedPaymentMethodId;
        Touch();
    }

    public void SetAuthorization(string authorizationId, string? status, string? expirationTime)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = status;
        AuthorizationExpirationTime = expirationTime;
        AuthorizedAt = DateTimeOffset.UtcNow;
        Touch();
    }

    public void SetCapture(string captureId, string? status, decimal capturedAmount, decimal? paypalFee, decimal? netAmount)
    {
        CaptureId = captureId;
        CaptureStatus = status;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        Touch();
    }

    public void AddRefund(decimal amount)
    {
        RefundedAmount += amount;
        Touch();
    }

    public void MarkAuthorizationVoided(string? status)
    {
        AuthorizationStatus = status ?? "VOIDED";
        Touch();
    }

    private void Touch()
    {
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
