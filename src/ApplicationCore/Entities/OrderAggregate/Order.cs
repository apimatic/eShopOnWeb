using System;
using System.Collections.Generic;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum OrderPaymentStatus
{
    AwaitingPayment,
    Authorized,
    Captured,
    PartiallyRefunded,
    Refunded,
    Cancelled,
    Failed
}

public enum OrderFulfilmentStatus
{
    NotFulfilled,
    Fulfilled,
    Cancelled
}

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
        PaymentReference = $"eshop-{Guid.NewGuid():N}";
        PaymentStatus = OrderPaymentStatus.AwaitingPayment;
        FulfilmentStatus = OrderFulfilmentStatus.NotFulfilled;
    }

    public string BuyerId { get; private set; }
    public string PaymentReference { get; private set; } = string.Empty;
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    public OrderPaymentStatus PaymentStatus { get; private set; } = OrderPaymentStatus.AwaitingPayment;
    public OrderFulfilmentStatus FulfilmentStatus { get; private set; } = OrderFulfilmentStatus.NotFulfilled;

    public string? PayPalOrderId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? PayPalAuthorizationStatus { get; private set; }
    public DateTimeOffset? PayPalAuthorizationCreateTime { get; private set; }
    public DateTimeOffset? PayPalAuthorizationExpirationTime { get; private set; }
    public string? PayPalCaptureId { get; private set; }
    public string? PayPalCaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public string? Currency { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public int? PaymentMethodId { get; private set; }
    public int PaymentAttemptCount { get; private set; }
    public int CaptureAttemptCount { get; private set; }
    public DateTimeOffset? PaidAt { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public DateTimeOffset? PaymentUpdatedAt { get; private set; }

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

    public int BeginPaymentAttempt()
    {
        PaymentAttemptCount++;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
        return PaymentAttemptCount;
    }

    public int BeginCaptureAttempt()
    {
        CaptureAttemptCount++;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
        return CaptureAttemptCount;
    }

    public void RecordAuthorization(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationCreateTime,
        DateTimeOffset? authorizationExpirationTime,
        string currency,
        int? paymentMethodId)
    {
        PayPalOrderId = payPalOrderId;
        PayPalAuthorizationId = authorizationId;
        PayPalAuthorizationStatus = authorizationStatus;
        PayPalAuthorizationCreateTime = authorizationCreateTime;
        PayPalAuthorizationExpirationTime = authorizationExpirationTime;
        Currency = currency;
        PaymentMethodId = paymentMethodId;
        PaymentStatus = OrderPaymentStatus.Authorized;
        PaidAt = DateTimeOffset.UtcNow;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordAuthorizationRenewed(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationCreateTime,
        DateTimeOffset? authorizationExpirationTime)
    {
        PayPalAuthorizationId = authorizationId;
        PayPalAuthorizationStatus = authorizationStatus;
        PayPalAuthorizationCreateTime = authorizationCreateTime;
        PayPalAuthorizationExpirationTime = authorizationExpirationTime;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordCapture(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal? paypalFee,
        decimal? netAmount,
        string currency)
    {
        PayPalCaptureId = captureId;
        PayPalCaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        Currency = currency;
        PaymentStatus = OrderPaymentStatus.Captured;
        FulfilmentStatus = OrderFulfilmentStatus.Fulfilled;
        FulfilledAt = DateTimeOffset.UtcNow;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordVoid()
    {
        if (!string.IsNullOrWhiteSpace(PayPalAuthorizationId))
        {
            PayPalAuthorizationStatus = "VOIDED";
        }

        PaymentStatus = OrderPaymentStatus.Cancelled;
        FulfilmentStatus = OrderFulfilmentStatus.Cancelled;
        CancelledAt = DateTimeOffset.UtcNow;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordRefund(decimal amount)
    {
        RefundedAmount += amount;
        if (RefundedAmount < 0)
        {
            RefundedAmount = 0;
        }

        var captured = CapturedAmount ?? Total();
        PaymentStatus = RefundedAmount >= captured
            ? OrderPaymentStatus.Refunded
            : OrderPaymentStatus.PartiallyRefunded;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordFailedPayment()
    {
        PaymentStatus = OrderPaymentStatus.Failed;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }
}
