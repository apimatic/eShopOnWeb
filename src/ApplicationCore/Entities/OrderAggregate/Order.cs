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

    public OrderPaymentStatus PaymentStatus { get; private set; } = OrderPaymentStatus.AwaitingPayment;
    public OrderFulfillmentStatus FulfillmentStatus { get; private set; } = OrderFulfillmentStatus.NotFulfilled;
    public string? Currency { get; private set; }
    public int PaymentAttempt { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? PayPalCaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? AuthorizedAmount { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public int? PaymentMethodId { get; private set; }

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

    public void BeginPaymentAttempt(string currency)
    {
        PaymentAttempt++;
        Currency = currency;
        PaymentStatus = OrderPaymentStatus.Authorizing;
        PayPalOrderId = null;
        PayPalAuthorizationId = null;
        AuthorizationStatus = null;
        AuthorizationExpiresAt = null;
        AuthorizedAmount = null;
        AuthorizedAt = null;
        PaymentMethodId = null;
    }

    public void SetPayPalOrderId(string paypalOrderId)
    {
        PayPalOrderId = paypalOrderId;
    }

    public void MarkAuthorized(
        string paypalOrderId,
        string authorizationId,
        string? authorizationStatus,
        DateTimeOffset? expiresAt,
        decimal amount,
        int? paymentMethodId)
    {
        PayPalOrderId = paypalOrderId;
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAmount = amount;
        AuthorizedAt = DateTimeOffset.UtcNow;
        PaymentMethodId = paymentMethodId;
        PaymentStatus = OrderPaymentStatus.Authorized;
    }

    public void MarkAuthorizationRenewed(string? authorizationId, string? authorizationStatus, DateTimeOffset? expiresAt)
    {
        if (!string.IsNullOrWhiteSpace(authorizationId))
        {
            PayPalAuthorizationId = authorizationId;
        }
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
    }

    public void MarkCaptured(
        string captureId,
        string? captureStatus,
        decimal capturedAmount,
        decimal? feeAmount,
        decimal? netAmount,
        string currency)
    {
        PayPalCaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = feeAmount;
        NetAmount = netAmount;
        Currency = currency;
        PaymentStatus = OrderPaymentStatus.Captured;
        FulfillmentStatus = OrderFulfillmentStatus.Fulfilled;
        FulfilledAt = DateTimeOffset.UtcNow;
    }

    public void MarkCancelled()
    {
        PaymentStatus = OrderPaymentStatus.Cancelled;
        FulfillmentStatus = OrderFulfillmentStatus.Cancelled;
        CancelledAt = DateTimeOffset.UtcNow;
    }

    public void MarkRefunded(decimal refundAmount, string? captureStatus)
    {
        RefundedAmount += refundAmount;
        if (CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value)
        {
            PaymentStatus = OrderPaymentStatus.Refunded;
            CaptureStatus = captureStatus ?? "REFUNDED";
        }
        else
        {
            PaymentStatus = OrderPaymentStatus.PartiallyRefunded;
            CaptureStatus = captureStatus ?? "PARTIALLY_REFUNDED";
        }
    }

    public void ResetFailedPaymentAttempt()
    {
        PaymentStatus = OrderPaymentStatus.AwaitingPayment;
        PayPalOrderId = null;
        PayPalAuthorizationId = null;
        AuthorizationStatus = null;
        AuthorizationExpiresAt = null;
    }
}
