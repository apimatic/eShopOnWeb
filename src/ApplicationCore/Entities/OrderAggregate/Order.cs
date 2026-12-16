using System;
using System.Collections.Generic;
using System.Linq;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class Order : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private Order() {}

    public Order(string buyerId, Address shipToAddress, List<OrderItem> items)
    {
        Guard.Against.NullOrEmpty(buyerId, nameof(buyerId));

        BuyerId = buyerId;
        ShipToAddress = shipToAddress;
        _orderItems = items;
    }

    public string BuyerId { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    private readonly List<OrderItem> _orderItems = new List<OrderItem>();
    public IReadOnlyCollection<OrderItem> OrderItems => _orderItems.AsReadOnly();

    private readonly List<PaymentRefund> _refunds = new List<PaymentRefund>();
    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public OrderStatus Status { get; private set; } = OrderStatus.AwaitingPayment;
    public PaymentStatus PaymentStatus { get; private set; } = PaymentStatus.Unpaid;

    public string Currency { get; private set; } = string.Empty;
    public string? InvoiceId { get; private set; }
    public string? PaymentCustomId { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? PayPalAuthorizationStatus { get; private set; }
    public DateTimeOffset? PaymentAuthorizedAt { get; private set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? PayPalCaptureId { get; private set; }
    public string? PayPalCaptureStatus { get; private set; }
    public DateTimeOffset? PaymentCapturedAt { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public int? SavedPaymentMethodId { get; private set; }
    public string? PaymentCardLast4 { get; private set; }
    public string? PaymentCardBrand { get; private set; }

    public decimal Total()
    {
        var total = 0m;
        foreach (var item in _orderItems)
        {
            total += item.UnitPrice * item.Units;
        }
        return total;
    }

    public void SetCurrency(string currency)
    {
        Currency = currency;
    }

    public void SetPaymentReference(string invoiceId, string customId)
    {
        InvoiceId = invoiceId;
        PaymentCustomId = customId;
    }

    public void SetPayPalOrderId(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
    }

    public void MarkAuthorized(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset authorizedAt,
        DateTimeOffset? authorizationCreatedAt,
        DateTimeOffset? authorizationExpiresAt,
        int? savedPaymentMethodId = null,
        string? cardLast4 = null,
        string? cardBrand = null)
    {
        PayPalOrderId = payPalOrderId;
        PayPalAuthorizationId = authorizationId;
        PayPalAuthorizationStatus = authorizationStatus;
        PaymentAuthorizedAt = authorizedAt;
        AuthorizationCreatedAt = authorizationCreatedAt ?? authorizedAt;
        AuthorizationExpiresAt = authorizationExpiresAt;
        SavedPaymentMethodId = savedPaymentMethodId;
        PaymentCardLast4 = cardLast4;
        PaymentCardBrand = cardBrand;
        PaymentStatus = PaymentStatus.Authorized;
        Status = OrderStatus.Authorized;
    }

    public void UpdateAuthorization(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset authorizedAt,
        DateTimeOffset? authorizationCreatedAt,
        DateTimeOffset? authorizationExpiresAt)
    {
        PayPalAuthorizationId = authorizationId;
        PayPalAuthorizationStatus = authorizationStatus;
        PaymentAuthorizedAt = authorizedAt;
        AuthorizationCreatedAt = authorizationCreatedAt ?? authorizedAt;
        AuthorizationExpiresAt = authorizationExpiresAt;
    }

    public void MarkCaptured(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        string currency,
        decimal? payPalFee,
        decimal? netAmount,
        DateTimeOffset capturedAt)
    {
        PayPalCaptureId = captureId;
        PayPalCaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        Currency = string.IsNullOrWhiteSpace(currency) ? Currency : currency;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        PaymentCapturedAt = capturedAt;
        PaymentStatus = PaymentStatus.Captured;
        Status = OrderStatus.Fulfilled;
    }

    public void MarkVoided()
    {
        PayPalAuthorizationStatus = "VOIDED";
        PaymentStatus = PaymentStatus.Voided;
        Status = OrderStatus.Cancelled;
    }

    public void MarkCancelled()
    {
        Status = OrderStatus.Cancelled;
    }

    public PaymentRefund AddRefund(
        string payPalRefundId,
        decimal amount,
        string currency,
        string status,
        string idempotencyKey,
        DateTimeOffset createdAt,
        string? noteToPayer = null)
    {
        var refund = new PaymentRefund(Id, payPalRefundId, amount, currency, status, idempotencyKey, createdAt, noteToPayer);
        _refunds.Add(refund);
        RefundedAmount += amount;

        var captured = CapturedAmount ?? Total();
        if (RefundedAmount >= captured)
        {
            RefundedAmount = captured;
            PaymentStatus = PaymentStatus.Refunded;
            Status = OrderStatus.Refunded;
            PayPalCaptureStatus = "REFUNDED";
        }
        else
        {
            PaymentStatus = PaymentStatus.PartiallyRefunded;
            Status = OrderStatus.PartiallyRefunded;
            PayPalCaptureStatus = "PARTIALLY_REFUNDED";
        }

        return refund;
    }
}
