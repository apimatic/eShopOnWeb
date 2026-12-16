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
        PaymentKey = Guid.NewGuid().ToString("N");
    }

    public string BuyerId { get; private set; }
    public string PaymentKey { get; private set; } = string.Empty;
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    public OrderStatus Status { get; private set; } = OrderStatus.AwaitingPayment;
    public PaymentStatus PaymentStatus { get; private set; } = PaymentStatus.Unpaid;
    public string? Currency { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public int PaymentAttempts { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public bool AuthorizationReauthorized { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset? PaidAt { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public DateTimeOffset? LastPaymentUpdatedAt { get; private set; }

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

    private readonly List<PaymentRefund> _refunds = new List<PaymentRefund>();
    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public decimal Total()
    {
        var total = 0m;
        foreach (var item in _orderItems)
        {
            total += item.UnitPrice * item.Units;
        }
        return total;
    }

    public int BeginPaymentAttempt(string currency)
    {
        Currency = currency;
        PaymentAttempts++;
        LastPaymentUpdatedAt = DateTimeOffset.UtcNow;
        return PaymentAttempts;
    }

    public void SetPayPalOrder(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
        LastPaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void ClearPayPalOrder()
    {
        PayPalOrderId = null;
        LastPaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkAuthorized(string authorizationId, string authorizationStatus, DateTimeOffset authorizedAt, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = authorizedAt;
        AuthorizationExpiresAt = expiresAt;
        Status = OrderStatus.Authorized;
        PaymentStatus = PaymentStatus.Authorized;
        PaidAt = authorizedAt;
        LastPaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkReauthorized(string authorizationId, string authorizationStatus, DateTimeOffset authorizedAt, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = authorizedAt;
        AuthorizationExpiresAt = expiresAt;
        AuthorizationReauthorized = true;
        LastPaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkCaptured(string captureId, string captureStatus, decimal capturedAmount, decimal? payPalFee, decimal? netAmount, string currency, DateTimeOffset fulfilledAt)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        Currency = currency;
        Status = OrderStatus.Fulfilled;
        PaymentStatus = PaymentStatus.Captured;
        FulfilledAt = fulfilledAt;
        LastPaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkVoided()
    {
        AuthorizationStatus = "VOIDED";
        Status = OrderStatus.Cancelled;
        PaymentStatus = PaymentStatus.Voided;
        CancelledAt = DateTimeOffset.UtcNow;
        LastPaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkCancelled()
    {
        Status = OrderStatus.Cancelled;
        if (PaymentStatus == PaymentStatus.Unpaid)
        {
            PaymentStatus = PaymentStatus.Unpaid;
        }
        CancelledAt = DateTimeOffset.UtcNow;
        LastPaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void AddRefund(PaymentRefund refund)
    {
        _refunds.Add(refund);
        RefundedAmount += refund.Amount;
        if (CapturedAmount > 0 && RefundedAmount >= CapturedAmount)
        {
            PaymentStatus = PaymentStatus.Refunded;
        }
        else if (RefundedAmount > 0)
        {
            PaymentStatus = PaymentStatus.PartiallyRefunded;
        }
        LastPaymentUpdatedAt = DateTimeOffset.UtcNow;
    }
}

