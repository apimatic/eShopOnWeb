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
    public string PaymentStatus { get; private set; } = PaymentStatuses.AwaitingPayment;
    public string FulfillmentStatus { get; private set; } = FulfillmentStatuses.NotFulfilled;
    public Payment? Payment { get; private set; }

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

    public void AttachPayment(Payment payment)
    {
        Payment = payment;
    }

    public void MarkAuthorized()
    {
        Status = OrderStatuses.Authorized;
        PaymentStatus = PaymentStatuses.Authorized;
        FulfillmentStatus = FulfillmentStatuses.NotFulfilled;
    }

    public void MarkFulfilled()
    {
        Status = OrderStatuses.Fulfilled;
        PaymentStatus = PaymentStatuses.Captured;
        FulfillmentStatus = FulfillmentStatuses.Fulfilled;
    }

    public void MarkCancelled()
    {
        Status = OrderStatuses.Cancelled;
        PaymentStatus = PaymentStatuses.Voided;
        FulfillmentStatus = FulfillmentStatuses.Cancelled;
    }

    public void MarkCancelledWithoutPayment()
    {
        Status = OrderStatuses.Cancelled;
        PaymentStatus = PaymentStatuses.Cancelled;
        FulfillmentStatus = FulfillmentStatuses.Cancelled;
    }

    public void MarkRefunded(decimal totalRefunded, decimal capturedAmount)
    {
        if (capturedAmount > 0 && totalRefunded >= capturedAmount)
        {
            Status = OrderStatuses.Refunded;
            PaymentStatus = PaymentStatuses.Refunded;
        }
        else
        {
            Status = OrderStatuses.PartiallyRefunded;
            PaymentStatus = PaymentStatuses.PartiallyRefunded;
        }
    }
}

public static class OrderStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Fulfilled = "Fulfilled";
    public const string Cancelled = "Cancelled";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
}

public static class PaymentStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Voided = "Voided";
    public const string Cancelled = "Cancelled";
    public const string Failed = "Failed";
}

public static class FulfillmentStatuses
{
    public const string NotFulfilled = "NotFulfilled";
    public const string Fulfilled = "Fulfilled";
    public const string Cancelled = "Cancelled";
}
