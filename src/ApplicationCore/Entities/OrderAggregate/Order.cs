using System;
using System.Collections.Generic;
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
        PaymentReference = Guid.NewGuid().ToString("N");
    }

    public string BuyerId { get; private set; }
    public string PaymentReference { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }
    public OrderPaymentStatus PaymentStatus { get; private set; } = OrderPaymentStatus.AwaitingPayment;
    public OrderFulfillmentStatus FulfillmentStatus { get; private set; } = OrderFulfillmentStatus.NotFulfilled;
    public string? PaymentCurrency { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? PayPalCaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset? PaidAt { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }

    private readonly List<OrderItem> _orderItems = new List<OrderItem>();
    private readonly List<OrderRefund> _refunds = new List<OrderRefund>();

    public IReadOnlyCollection<OrderItem> OrderItems => _orderItems.AsReadOnly();
    public IReadOnlyCollection<OrderRefund> Refunds => _refunds.AsReadOnly();

    public decimal Total()
    {
        var total = 0m;
        foreach (var item in _orderItems)
        {
            total += item.UnitPrice * item.Units;
        }
        return total;
    }

    public void SetPaymentCurrency(string currency)
    {
        Guard.Against.NullOrWhiteSpace(currency, nameof(currency));
        PaymentCurrency = currency;
    }

    public void SetPayPalOrderId(string payPalOrderId)
    {
        Guard.Against.NullOrWhiteSpace(payPalOrderId, nameof(payPalOrderId));
        PayPalOrderId = payPalOrderId;
    }

    public void RecordAuthorization(string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        string currency,
        DateTimeOffset paidAt)
    {
        Guard.Against.NullOrWhiteSpace(payPalOrderId, nameof(payPalOrderId));
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));
        PayPalOrderId = payPalOrderId;
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        PaymentCurrency = currency;
        PaymentStatus = OrderPaymentStatus.Authorized;
        PaidAt = paidAt;
    }

    public void RecordReauthorization(string authorizationId, string authorizationStatus, DateTimeOffset? expiresAt)
    {
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
    }

    public void RecordAuthorizationStatus(string authorizationStatus, DateTimeOffset? expiresAt)
    {
        AuthorizationStatus = authorizationStatus;
        if (expiresAt.HasValue)
        {
            AuthorizationExpiresAt = expiresAt;
        }
    }

    public void RecordCapture(string captureId,
        string captureStatus,
        decimal capturedAmount,
        string currency,
        decimal? payPalFee,
        decimal? netAmount,
        DateTimeOffset fulfilledAt)
    {
        Guard.Against.NullOrWhiteSpace(captureId, nameof(captureId));
        PayPalCaptureId = captureId;
        CaptureStatus = captureStatus;
        AuthorizationStatus = "CAPTURED";
        CapturedAmount = capturedAmount;
        PaymentCurrency = currency;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        PaymentStatus = OrderPaymentStatus.Captured;
        FulfillmentStatus = OrderFulfillmentStatus.Fulfilled;
        FulfilledAt = fulfilledAt;
    }

    public void RecordCancellation(string? authorizationStatus, DateTimeOffset cancelledAt)
    {
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }
        PaymentStatus = OrderPaymentStatus.Cancelled;
        FulfillmentStatus = OrderFulfillmentStatus.Cancelled;
        CancelledAt = cancelledAt;
    }

    public void RecordRefund(OrderRefund refund)
    {
        Guard.Against.Null(refund, nameof(refund));
        _refunds.Add(refund);
        RefundedAmount += refund.Amount;
        if (CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value)
        {
            PaymentStatus = OrderPaymentStatus.Refunded;
            CaptureStatus = "REFUNDED";
        }
        else
        {
            PaymentStatus = OrderPaymentStatus.PartiallyRefunded;
            CaptureStatus = "PARTIALLY_REFUNDED";
        }
    }
}
