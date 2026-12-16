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

    public OrderPaymentState PaymentState { get; private set; } = OrderPaymentState.AwaitingPayment;
    public string PaymentNonce { get; private set; } = Guid.NewGuid().ToString("N");
    public string? Currency { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public decimal? AuthorizedAmount { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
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

    public void SetCurrency(string currency)
    {
        Guard.Against.NullOrWhiteSpace(currency, nameof(currency));
        Currency = currency;
    }

    public void SetPayPalOrderId(string payPalOrderId)
    {
        Guard.Against.NullOrWhiteSpace(payPalOrderId, nameof(payPalOrderId));
        PayPalOrderId = payPalOrderId;
    }

    public void MarkAuthorized(string payPalOrderId, string authorizationId, string? authorizationStatus,
        DateTimeOffset? expiresAt, decimal authorizedAmount, string currency)
    {
        Guard.Against.NullOrWhiteSpace(payPalOrderId, nameof(payPalOrderId));
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));

        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAmount = authorizedAmount;
        Currency = currency;
        AuthorizedAt = DateTimeOffset.UtcNow;
        PaymentState = OrderPaymentState.Authorized;
    }

    public void UpdateAuthorization(string authorizationId, string? authorizationStatus,
        DateTimeOffset? expiresAt, decimal authorizedAmount)
    {
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));

        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAmount = authorizedAmount;
    }

    public void MarkFulfilled(string captureId, string? captureStatus, decimal capturedAmount,
        decimal? payPalFee, decimal? netAmount, string currency)
    {
        Guard.Against.NullOrWhiteSpace(captureId, nameof(captureId));

        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        Currency = currency;
        FulfilledAt = DateTimeOffset.UtcNow;
        PaymentState = OrderPaymentState.Fulfilled;
    }

    public void MarkCancelled()
    {
        CancelledAt = DateTimeOffset.UtcNow;
        PaymentState = OrderPaymentState.Cancelled;
    }

    public void ApplyRefund(decimal amount)
    {
        Guard.Against.NegativeOrZero(amount, nameof(amount));

        RefundedAmount += amount;
        if (CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value)
        {
            PaymentState = OrderPaymentState.Refunded;
        }
        else
        {
            PaymentState = OrderPaymentState.PartiallyRefunded;
        }
    }
}
