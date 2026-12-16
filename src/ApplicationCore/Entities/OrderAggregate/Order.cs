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
        Status = OrderStatus.AwaitingPayment;
    }

    public string BuyerId { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    public OrderStatus Status { get; private set; } = OrderStatus.AwaitingPayment;
    public string? Currency { get; private set; }
    public string PaymentReference { get; private set; } = Guid.NewGuid().ToString("N");

    public string? PayPalOrderId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }

    public string? PayPalCaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }

    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }

    public string? CardBrand { get; private set; }
    public string? CardLast4 { get; private set; }
    public int? PaymentMethodId { get; private set; }
    public string? PaymentFailureReason { get; private set; }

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

    public void EnsurePaymentReference()
    {
        if (string.IsNullOrWhiteSpace(PaymentReference))
        {
            PaymentReference = Guid.NewGuid().ToString("N");
        }
    }

    public void MarkAuthorized(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        string? cardBrand,
        string? cardLast4,
        int? paymentMethodId,
        DateTimeOffset authorizedAt)
    {
        Guard.Against.NullOrEmpty(payPalOrderId, nameof(payPalOrderId));
        Guard.Against.NullOrEmpty(authorizationId, nameof(authorizationId));

        PayPalOrderId = payPalOrderId;
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = authorizedAt;
        CardBrand = cardBrand;
        CardLast4 = cardLast4;
        PaymentMethodId = paymentMethodId;
        PaymentFailureReason = null;
        Status = OrderStatus.Authorized;
    }

    public void MarkAuthorizationRenewed(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        DateTimeOffset renewedAt)
    {
        if (!string.IsNullOrWhiteSpace(authorizationId))
        {
            PayPalAuthorizationId = authorizationId;
        }

        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAt = renewedAt;
    }

    public void UpdateAuthorizationState(string? authorizationId, string? authorizationStatus, DateTimeOffset? expiresAt)
    {
        if (!string.IsNullOrWhiteSpace(authorizationId))
        {
            PayPalAuthorizationId = authorizationId;
        }

        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }

        if (expiresAt.HasValue)
        {
            AuthorizationExpiresAt = expiresAt;
        }
    }

    public void MarkFulfilled(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal paypalFee,
        decimal netAmount,
        DateTimeOffset fulfilledAt)
    {
        Guard.Against.NullOrEmpty(captureId, nameof(captureId));

        PayPalCaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        FulfilledAt = fulfilledAt;
        AuthorizationStatus = "CAPTURED";
        Status = OrderStatus.Fulfilled;
    }

    public void MarkCancelled(string? authorizationStatus, DateTimeOffset cancelledAt)
    {
        AuthorizationStatus = authorizationStatus ?? "VOIDED";
        CancelledAt = cancelledAt;
        Status = OrderStatus.Cancelled;
    }

    public void ApplyRefund(decimal amount, string? captureStatus)
    {
        Guard.Against.NegativeOrZero(amount, nameof(amount));
        RefundedAmount += amount;

        var captured = CapturedAmount ?? 0m;
        if (captured > 0m && RefundedAmount >= captured)
        {
            Status = OrderStatus.Refunded;
            CaptureStatus = string.IsNullOrWhiteSpace(captureStatus) ? "REFUNDED" : captureStatus;
        }
        else
        {
            Status = OrderStatus.PartiallyRefunded;
            CaptureStatus = string.IsNullOrWhiteSpace(captureStatus) ? "PARTIALLY_REFUNDED" : captureStatus;
        }
    }

    public void RecordPaymentFailure(string reason)
    {
        PaymentFailureReason = reason;
    }
}
