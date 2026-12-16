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
    }

    public string BuyerId { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    public OrderPaymentStatus PaymentStatus { get; private set; } = OrderPaymentStatus.AwaitingPayment;
    public OrderFulfilmentStatus FulfilmentStatus { get; private set; } = OrderFulfilmentStatus.NotFulfilled;
    public string? PaymentCurrency { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public string? PayPalCaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public string? PaymentAttemptKey { get; private set; }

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

    public void SetPaymentAttempt(string attemptKey)
    {
        PaymentAttemptKey = attemptKey;
    }

    public void SetPaymentCurrency(string currency)
    {
        PaymentCurrency = currency;
    }

    public void ClearPaymentAttempt()
    {
        PaymentAttemptKey = null;
    }

    public void MarkAuthorized(
        string paypalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        string currency,
        DateTimeOffset now)
    {
        PayPalOrderId = paypalOrderId;
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        PaymentCurrency = currency;
        AuthorizedAt = now;
        PaymentStatus = OrderPaymentStatus.Authorized;
        PaymentAttemptKey = null;
    }

    public void MarkReauthorized(string authorizationId, string authorizationStatus, DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(authorizationId))
        {
            PayPalAuthorizationId = authorizationId;
        }
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = now;
    }

    public void MarkFulfilled(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal paypalFee,
        decimal netAmount,
        DateTimeOffset now)
    {
        PayPalCaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        FulfilledAt = now;
        FulfilmentStatus = OrderFulfilmentStatus.Fulfilled;
        PaymentStatus = OrderPaymentStatus.Captured;
    }

    public void MarkCancelled(DateTimeOffset now)
    {
        CancelledAt = now;
        FulfilmentStatus = OrderFulfilmentStatus.Cancelled;
        PaymentStatus = OrderPaymentStatus.Cancelled;
        PaymentAttemptKey = null;
    }

    public void ApplyRefund(decimal refundAmount)
    {
        RefundedAmount += refundAmount;
        var captured = CapturedAmount ?? 0m;
        PaymentStatus = RefundedAmount >= captured
            ? OrderPaymentStatus.Refunded
            : OrderPaymentStatus.PartiallyRefunded;
    }

    public decimal RemainingRefundableAmount()
    {
        var captured = CapturedAmount ?? 0m;
        return Math.Max(0m, captured - RefundedAmount);
    }
}
