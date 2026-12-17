using System;
using System.Collections.Generic;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class Order : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private Order() {}

    public Order(string buyerId, Address shipToAddress, List<OrderItem> items, string? currency = null)
    {
        Guard.Against.NullOrEmpty(buyerId, nameof(buyerId));

        BuyerId = buyerId;
        ShipToAddress = shipToAddress;
        _orderItems = items;
        Currency = currency;
        Status = OrderStatus.AwaitingPayment;
        PaymentStatus = PaymentStatus.AwaitingPayment;
    }

    public string BuyerId { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    public OrderStatus Status { get; private set; } = OrderStatus.AwaitingPayment;
    public PaymentStatus PaymentStatus { get; private set; } = PaymentStatus.AwaitingPayment;
    public string? Currency { get; private set; }

    public string? PayPalOrderId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? PayPalAuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }

    public string? PayPalCaptureId { get; private set; }
    public string? PayPalCaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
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

    public void SetPayPalOrderId(string paypalOrderId)
    {
        Guard.Against.NullOrWhiteSpace(paypalOrderId, nameof(paypalOrderId));
        PayPalOrderId = paypalOrderId;
    }

    public void MarkAuthorized(
        string paypalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        DateTimeOffset authorizedAt)
    {
        Guard.Against.NullOrWhiteSpace(paypalOrderId, nameof(paypalOrderId));
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));

        PayPalOrderId = paypalOrderId;
        PayPalAuthorizationId = authorizationId;
        PayPalAuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = authorizedAt;
        PaymentStatus = PaymentStatus.Authorized;
    }

    public void MarkAuthorizationRenewed(string authorizationId, string status, DateTimeOffset? expiresAt)
    {
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));
        PayPalAuthorizationId = authorizationId;
        PayPalAuthorizationStatus = status;
        AuthorizationExpiresAt = expiresAt;
    }

    public void MarkCaptured(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal? paypalFee,
        decimal? netAmount,
        DateTimeOffset fulfilledAt)
    {
        Guard.Against.NullOrWhiteSpace(captureId, nameof(captureId));

        PayPalCaptureId = captureId;
        PayPalCaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        FulfilledAt = fulfilledAt;
        Status = OrderStatus.Fulfilled;
        PaymentStatus = PaymentStatus.Captured;
    }

    public void MarkCancelled(string? authorizationStatus, DateTimeOffset cancelledAt)
    {
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            PayPalAuthorizationStatus = authorizationStatus;
        }

        CancelledAt = cancelledAt;
        Status = OrderStatus.Cancelled;
        PaymentStatus = PaymentStatus.Voided;
    }

    public void MarkRefunded(decimal totalRefunded)
    {
        RefundedAmount = totalRefunded;
        if (totalRefunded <= 0m)
        {
            return;
        }

        if (CapturedAmount.HasValue && totalRefunded >= CapturedAmount.Value)
        {
            PaymentStatus = PaymentStatus.Refunded;
        }
        else
        {
            PaymentStatus = PaymentStatus.PartiallyRefunded;
        }
    }
}
