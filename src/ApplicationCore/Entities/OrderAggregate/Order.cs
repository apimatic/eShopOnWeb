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

    // DDD Patterns comment
    // Using a private collection field, better for DDD Aggregate's encapsulation
    // so OrderItems cannot be added from "outside the AggregateRoot" directly to the collection,
    // but only through the method Order.AddOrderItem() which includes behavior.
    private readonly List<OrderItem> _orderItems = new List<OrderItem>();

    // Using List<>.AsReadOnly() 
    // This will create a read only wrapper around the private list so is protected against "external updates".
    // It's much cheaper than .ToList() because it will not have to copy all items in a new collection. (Just one heap alloc for the wrapper instance)
    //https://msdn.microsoft.com/en-us/library/e78dcd75(v=vs.110).aspx 
    public IReadOnlyCollection<OrderItem> OrderItems => _orderItems.AsReadOnly();

    private readonly List<OrderRefund> _refunds = new List<OrderRefund>();
    public IReadOnlyCollection<OrderRefund> Refunds => _refunds.AsReadOnly();

    public string Currency { get; private set; } = string.Empty;
    public OrderPaymentStatus PaymentStatus { get; private set; } = OrderPaymentStatus.AwaitingPayment;
    public OrderFulfillmentStatus FulfillmentStatus { get; private set; } = OrderFulfillmentStatus.NotFulfilled;

    public string? PayPalOrderId { get; private set; }
    public string? PayPalInvoiceId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? PayPalAuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }

    public string? PayPalCaptureId { get; private set; }
    public string? PayPalCaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public decimal RefundedAmount { get; private set; }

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
        Guard.Against.NullOrEmpty(currency, nameof(currency));
        Currency = currency;
    }

    public void MarkAuthorized(string payPalOrderId, string? invoiceId, string authorizationId, string authorizationStatus, DateTimeOffset? expiresAt, DateTimeOffset authorizedAt)
    {
        PayPalOrderId = payPalOrderId;
        PayPalInvoiceId = invoiceId;
        PayPalAuthorizationId = authorizationId;
        PayPalAuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = authorizedAt;
        PaymentStatus = OrderPaymentStatus.Authorized;
    }

    public void MarkAuthorizationRenewed(string? authorizationId, string authorizationStatus, DateTimeOffset? expiresAt, DateTimeOffset renewedAt)
    {
        if (!string.IsNullOrWhiteSpace(authorizationId))
        {
            PayPalAuthorizationId = authorizationId;
        }
        PayPalAuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = renewedAt;
    }

    public void MarkCaptured(string captureId, string captureStatus, decimal capturedAmount, decimal payPalFee, decimal netAmount, DateTimeOffset fulfilledAt)
    {
        PayPalCaptureId = captureId;
        PayPalCaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        if (!string.IsNullOrWhiteSpace(PayPalAuthorizationId))
        {
            PayPalAuthorizationStatus = "CAPTURED";
        }
        PaymentStatus = OrderPaymentStatus.Captured;
        FulfillmentStatus = OrderFulfillmentStatus.Fulfilled;
        FulfilledAt = fulfilledAt;
    }

    public void MarkCancelled(DateTimeOffset cancelledAt)
    {
        if (!string.IsNullOrWhiteSpace(PayPalAuthorizationId))
        {
            PayPalAuthorizationStatus = "VOIDED";
        }
        PaymentStatus = OrderPaymentStatus.Cancelled;
        FulfillmentStatus = OrderFulfillmentStatus.Cancelled;
        CancelledAt = cancelledAt;
    }

    public void AddRefund(OrderRefund refund)
    {
        _refunds.Add(refund);
        RefundedAmount += refund.Amount;

        if (CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value)
        {
            PaymentStatus = OrderPaymentStatus.Refunded;
            PayPalCaptureStatus = "REFUNDED";
        }
        else
        {
            PaymentStatus = OrderPaymentStatus.PartiallyRefunded;
            PayPalCaptureStatus = "PARTIALLY_REFUNDED";
        }
    }
}
