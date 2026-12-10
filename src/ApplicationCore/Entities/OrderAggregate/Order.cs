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

    /// <summary>Payment and fulfilment state. Orders start awaiting payment.</summary>
    public OrderStatus Status { get; private set; } = OrderStatus.AwaitingPayment;

    public DateTimeOffset? FulfilledAt { get; private set; }

    public DateTimeOffset? CancelledAt { get; private set; }

    /// <summary>The order's payment, once a payment was attempted.</summary>
    public OrderPayment? Payment { get; private set; }

    /// <summary>Starts (or restarts, after a failed attempt) the payment of this order.</summary>
    public OrderPayment BeginPayment(string currency)
    {
        if (Status is not (OrderStatus.AwaitingPayment))
        {
            throw new InvalidOperationException($"Order {Id} cannot be paid in status {Status}.");
        }

        Payment ??= new OrderPayment(currency, Total());
        return Payment;
    }

    public void MarkPaymentAuthorized()
    {
        Status = OrderStatus.PaymentAuthorized;
    }

    public void MarkPaymentPending()
    {
        Status = OrderStatus.PaymentPending;
    }

    public void MarkAwaitingPayment()
    {
        Status = OrderStatus.AwaitingPayment;
    }

    public void MarkFulfilled(DateTimeOffset now)
    {
        Status = OrderStatus.Fulfilled;
        FulfilledAt = now;
    }

    public void MarkCancelled(DateTimeOffset now)
    {
        Status = OrderStatus.Cancelled;
        CancelledAt = now;
    }

    public decimal Total()
    {
        var total = 0m;
        foreach (var item in _orderItems)
        {
            total += item.UnitPrice * item.Units;
        }
        return total;
    }
}
