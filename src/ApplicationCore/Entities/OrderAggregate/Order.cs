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

    /// <summary>Payment/fulfilment state. A new order awaits payment.</summary>
    public OrderStatus Status { get; private set; } = OrderStatus.AwaitingPayment;

    /// <summary>The provider-side payment, once the order has been paid for (authorized).</summary>
    public OrderPayment? Payment { get; private set; }

    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }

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

    /// <summary>The order total is now held by the payment provider.</summary>
    public void MarkPaymentAuthorized(OrderPayment payment)
    {
        Guard.Against.Null(payment, nameof(payment));
        if (Status != OrderStatus.AwaitingPayment)
        {
            throw new InvalidOperationException($"Order {Id} cannot be paid while it is {Status}.");
        }

        Payment = payment;
        Status = OrderStatus.PaymentAuthorized;
    }

    /// <summary>The hold can no longer be used (expired and not renewable): the shopper has to pay again.</summary>
    public void ReturnToAwaitingPayment()
    {
        if (Status != OrderStatus.PaymentAuthorized)
        {
            throw new InvalidOperationException($"Order {Id} is {Status}; only an authorized order can be returned to awaiting payment.");
        }

        Status = OrderStatus.AwaitingPayment;
    }

    public void MarkFulfilled(DateTimeOffset fulfilledAt)
    {
        if (Status != OrderStatus.PaymentAuthorized || Payment is null || !Payment.IsCaptured)
        {
            throw new InvalidOperationException($"Order {Id} can only be fulfilled once its payment is captured.");
        }

        Status = OrderStatus.Fulfilled;
        FulfilledAt = fulfilledAt;
    }

    public void MarkCancelled(DateTimeOffset cancelledAt)
    {
        if (Status is OrderStatus.Fulfilled)
        {
            throw new InvalidOperationException($"Order {Id} is already fulfilled; refund it instead of cancelling.");
        }

        Status = OrderStatus.Cancelled;
        CancelledAt = cancelledAt;
    }
}
