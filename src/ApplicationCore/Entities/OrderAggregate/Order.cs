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
        Currency = currency ?? string.Empty;
        PaymentReference = $"ESHOP-ORDER-{Guid.NewGuid():N}";
        Status = OrderStatus.AwaitingPayment;
        PaymentStatus = PaymentStatus.Pending;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public string BuyerId { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    public OrderStatus Status { get; private set; }
    public PaymentStatus PaymentStatus { get; private set; }
    public string Currency { get; private set; }
    public string PaymentReference { get; private set; }

    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public int? PaymentMethodId { get; private set; }
    public int PaymentAttempt { get; private set; }
    public DateTimeOffset? PaidAt { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }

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

    public void BeginPaymentAttempt()
    {
        PaymentAttempt++;
        PaymentStatus = PaymentStatus.Processing;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkPaymentFailed()
    {
        PaymentStatus = PaymentStatus.Failed;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkAuthorized(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationExpiresAt,
        int? paymentMethodId)
    {
        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
        PaymentMethodId = paymentMethodId;
        PaymentStatus = PaymentStatus.Authorized;
        Status = OrderStatus.Authorized;
        PaidAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkAuthorizationRenewed(string authorizationId, string authorizationStatus, DateTimeOffset? authorizationExpiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkAuthorizationStatus(string authorizationStatus)
    {
        AuthorizationStatus = authorizationStatus;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkFulfilled(
        string captureId,
        string captureStatus,
        decimal? capturedAmount,
        decimal? payPalFee,
        decimal? netAmount)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        PaymentStatus = PaymentStatus.Captured;
        Status = OrderStatus.Fulfilled;
        FulfilledAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkCancelled(bool hadAuthorization)
    {
        PaymentStatus = hadAuthorization ? PaymentStatus.Voided : PaymentStatus.Cancelled;
        if (hadAuthorization)
        {
            AuthorizationStatus = "VOIDED";
        }
        Status = OrderStatus.Cancelled;
        CancelledAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkRefunded(decimal totalRefunded, decimal capturedAmount)
    {
        RefundedAmount = totalRefunded;
        var fullyRefunded = capturedAmount > 0 && decimal.Round(totalRefunded, 2) >= decimal.Round(capturedAmount, 2);
        PaymentStatus = fullyRefunded ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        Status = fullyRefunded ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
