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
        PaymentReference = $"ESHOP-{Guid.NewGuid():N}";
    }

    public string BuyerId { get; private set; }
    public string PaymentReference { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    public OrderPaymentStatus PaymentStatus { get; private set; } = OrderPaymentStatus.AwaitingPayment;
    public OrderFulfillmentStatus FulfillmentStatus { get; private set; } = OrderFulfillmentStatus.NotFulfilled;
    public string? PaymentCurrency { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public int? UsedPaymentMethodId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public string? PaymentFailureReason { get; private set; }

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

    public decimal Total()
    {
        var total = 0m;
        foreach (var item in _orderItems)
        {
            total += item.UnitPrice * item.Units;
        }
        return total;
    }

    public void SetPayPalOrderId(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
    }

    public void SetPaymentAuthorized(
        string payPalOrderId,
        string authorizationId,
        string? authorizationStatus,
        DateTimeOffset authorizedAt,
        DateTimeOffset? authorizationExpiresAt,
        string currency,
        int? usedPaymentMethodId)
    {
        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizedAt = authorizedAt;
        AuthorizationExpiresAt = authorizationExpiresAt;
        PaymentCurrency = currency;
        UsedPaymentMethodId = usedPaymentMethodId;
        PaymentStatus = OrderPaymentStatus.Authorized;
        PaymentFailureReason = null;
    }

    public void SetAuthorizationRenewed(
        string authorizationId,
        string? authorizationStatus,
        DateTimeOffset authorizedAt,
        DateTimeOffset? authorizationExpiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizedAt = authorizedAt;
        AuthorizationExpiresAt = authorizationExpiresAt;
    }

    public void SetPaymentCancelled(string? authorizationStatus, DateTimeOffset cancelledAt)
    {
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }
        PaymentStatus = OrderPaymentStatus.Cancelled;
        FulfillmentStatus = OrderFulfillmentStatus.Cancelled;
        CancelledAt = cancelledAt;
    }

    public void SetPaymentFulfilled(
        string captureId,
        string? captureStatus,
        decimal capturedAmount,
        decimal payPalFee,
        decimal netAmount,
        string currency,
        DateTimeOffset capturedAt)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        PaymentCurrency = currency;
        CapturedAt = capturedAt;
        FulfilledAt = capturedAt;
        AuthorizationStatus = "CAPTURED";
        PaymentStatus = OrderPaymentStatus.Captured;
        FulfillmentStatus = OrderFulfillmentStatus.Fulfilled;
        PaymentFailureReason = null;
    }

    public void SetRefundedAmount(decimal refundedAmount)
    {
        RefundedAmount = refundedAmount;
        if (CapturedAmount.HasValue && refundedAmount >= CapturedAmount.Value)
        {
            PaymentStatus = OrderPaymentStatus.Refunded;
        }
        else if (refundedAmount > 0)
        {
            PaymentStatus = OrderPaymentStatus.PartiallyRefunded;
        }
    }

    public void MarkPaymentUnknown(string reason)
    {
        PaymentStatus = OrderPaymentStatus.Unknown;
        PaymentFailureReason = reason;
    }

    public void SetPaymentFailureReason(string? reason)
    {
        PaymentFailureReason = reason;
    }
}
