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
    public string Status { get; private set; } = OrderStatuses.AwaitingPayment;
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public OrderPayment? Payment { get; private set; }

    public OrderPayment InitializePayment(string currency)
    {
        if (Payment != null)
        {
            return Payment;
        }

        Payment = new OrderPayment(Id, Total(), currency);
        return Payment;
    }

    public void MarkAuthorized()
    {
        Status = OrderStatuses.Authorized;
    }

    public void MarkFulfilled()
    {
        Status = OrderStatuses.Fulfilled;
        FulfilledAt = DateTimeOffset.UtcNow;
    }

    public void MarkCancelled()
    {
        Status = OrderStatuses.Cancelled;
        CancelledAt = DateTimeOffset.UtcNow;
    }

    public void MarkPartiallyRefunded()
    {
        Status = OrderStatuses.PartiallyRefunded;
    }

    public void MarkRefunded()
    {
        Status = OrderStatuses.Refunded;
    }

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
}
