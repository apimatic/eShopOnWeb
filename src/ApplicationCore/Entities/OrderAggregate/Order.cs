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

    public PaymentStatus PaymentStatus { get; private set; } = PaymentStatus.AwaitingPayment;
    public FulfilmentStatus FulfilmentStatus { get; private set; } = FulfilmentStatus.NotFulfilled;
    public string? Currency { get; private set; }
    public string? PaymentReference { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? PayPalCaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public DateTimeOffset? LastPaymentUpdateAt { get; private set; }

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
        Guard.Against.NullOrEmpty(currency, nameof(currency));
        Currency = currency;
    }

    public void SetPayPalOrderId(string payPalOrderId)
    {
        Guard.Against.NullOrEmpty(payPalOrderId, nameof(payPalOrderId));
        PayPalOrderId = payPalOrderId;
    }

    public void SetPaymentReference(string paymentReference)
    {
        Guard.Against.NullOrEmpty(paymentReference, nameof(paymentReference));
        PaymentReference = paymentReference;
    }

    public void ClearPendingPayPalOrder()
    {
        PayPalOrderId = null;
        PaymentReference = null;
    }

    public void MarkAuthorized(string authorizationId, string authorizationStatus, DateTimeOffset? expiresAt,
        string currency, DateTimeOffset at)
    {
        Guard.Against.NullOrEmpty(authorizationId, nameof(authorizationId));
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        Currency = currency;
        AuthorizedAt = at;
        PaymentStatus = PaymentStatus.Authorized;
        LastPaymentUpdateAt = at;
    }

    public void MarkReauthorized(string authorizationId, string authorizationStatus, DateTimeOffset? expiresAt,
        DateTimeOffset at)
    {
        Guard.Against.NullOrEmpty(authorizationId, nameof(authorizationId));
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = at;
        LastPaymentUpdateAt = at;
    }

    public void MarkCaptured(string captureId, string captureStatus, decimal capturedAmount, decimal? payPalFee,
        decimal? netAmount, DateTimeOffset at)
    {
        Guard.Against.NullOrEmpty(captureId, nameof(captureId));
        PayPalCaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        CapturedAt = at;
        FulfilledAt = at;
        FulfilmentStatus = FulfilmentStatus.Fulfilled;
        PaymentStatus = PaymentStatus.Captured;
        LastPaymentUpdateAt = at;
    }

    public void MarkCancelled(DateTimeOffset at)
    {
        CancelledAt = at;
        FulfilmentStatus = FulfilmentStatus.Cancelled;
        PaymentStatus = PaymentStatus.Cancelled;
        if (!string.IsNullOrEmpty(PayPalAuthorizationId) && AuthorizationStatus != "CAPTURED")
        {
            AuthorizationStatus = "VOIDED";
        }
        LastPaymentUpdateAt = at;
    }

    public void UpdatePaymentStatusForRefunds(decimal totalRefunded, DateTimeOffset at)
    {
        if (CapturedAmount.HasValue && totalRefunded >= CapturedAmount.Value)
        {
            PaymentStatus = PaymentStatus.Refunded;
        }
        else if (totalRefunded > 0)
        {
            PaymentStatus = PaymentStatus.PartiallyRefunded;
        }
        LastPaymentUpdateAt = at;
    }
}
