using System;
using System.Collections.Generic;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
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
    public string PaymentReference { get; private set; } = string.Empty;
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }
    public OrderStatus Status { get; private set; } = OrderStatus.AwaitingPayment;
    public string Currency { get; private set; } = string.Empty;
    public OrderPayment? Payment { get; private set; }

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

    public void SetCurrency(string currency)
    {
        Currency = currency;
    }

    public void SetPayment(OrderPayment payment)
    {
        Payment = payment;
    }

    public void MarkAuthorized()
    {
        Status = OrderStatus.Authorized;
    }

    public void MarkFulfilled()
    {
        Status = OrderStatus.Fulfilled;
    }

    public void MarkCancelled()
    {
        Status = OrderStatus.Cancelled;
    }

    public void RefreshRefundStatus()
    {
        if (Payment is null || Payment.CapturedAmount is null)
        {
            return;
        }

        var refunded = 0m;
        foreach (var refund in Payment.Refunds)
        {
            if (!string.Equals(refund.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(refund.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                refunded += refund.Amount;
            }
        }

        if (refunded >= Payment.CapturedAmount.Value)
        {
            Status = OrderStatus.Refunded;
        }
        else if (refunded > 0m)
        {
            Status = OrderStatus.PartiallyRefunded;
        }
    }
}
