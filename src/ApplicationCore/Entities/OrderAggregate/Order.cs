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
    public DateTimeOffset? FulfilledAt { get; private set; }

    public void MarkAuthorized()
    {
        PaymentStatus = OrderPaymentStatus.Authorized;
    }

    public void MarkCaptured()
    {
        PaymentStatus = OrderPaymentStatus.Captured;
        FulfilmentStatus = OrderFulfilmentStatus.Fulfilled;
        FulfilledAt = DateTimeOffset.UtcNow;
    }

    public void MarkCancelled()
    {
        PaymentStatus = OrderPaymentStatus.Cancelled;
        FulfilmentStatus = OrderFulfilmentStatus.Cancelled;
    }

    public void MarkPaymentFailed()
    {
        if (PaymentStatus == OrderPaymentStatus.AwaitingPayment)
        {
            PaymentStatus = OrderPaymentStatus.Failed;
        }
    }

    public void MarkRefunded(decimal totalRefunded, decimal capturedAmount)
    {
        PaymentStatus = totalRefunded >= capturedAmount
            ? OrderPaymentStatus.Refunded
            : OrderPaymentStatus.PartiallyRefunded;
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
