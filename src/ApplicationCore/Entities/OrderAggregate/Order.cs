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
    public string FulfilmentStatus { get; private set; } = FulfilmentStatuses.NotFulfilled;
    public string Currency { get; private set; } = string.Empty;
    public string? PaymentReference { get; private set; }

    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public int AuthorizationReauthorizationCount { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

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

    private readonly List<Refund> _refunds = new List<Refund>();
    public IReadOnlyCollection<Refund> Refunds => _refunds.AsReadOnly();

    public decimal Total()
    {
        var total = 0m;
        foreach (var item in _orderItems)
        {
            total += item.UnitPrice * item.Units;
        }
        return total;
    }

    public void SetPaymentReference(string paymentReference)
    {
        PaymentReference = paymentReference;
    }

    public void SetCurrency(string currency)
    {
        Currency = currency;
    }

    public void MarkAuthorized(string payPalOrderId, string authorizationId, string authorizationStatus,
        DateTimeOffset authorizationCreatedAt, DateTimeOffset? authorizationExpiresAt, string currency)
    {
        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizedAt = DateTimeOffset.UtcNow;
        AuthorizationCreatedAt = authorizationCreatedAt;
        AuthorizationExpiresAt = authorizationExpiresAt;
        Currency = currency;
        Status = OrderStatuses.Authorized;
    }

    public void MarkReauthorized(string authorizationId, string authorizationStatus,
        DateTimeOffset authorizationCreatedAt, DateTimeOffset? authorizationExpiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = authorizationCreatedAt;
        AuthorizationExpiresAt = authorizationExpiresAt;
        AuthorizationReauthorizationCount++;
    }

    public void MarkCaptured(string captureId, string captureStatus, decimal capturedAmount,
        decimal payPalFee, decimal netAmount, DateTimeOffset capturedAt)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        CapturedAt = capturedAt;
        FulfilledAt = DateTimeOffset.UtcNow;
        FulfilmentStatus = FulfilmentStatuses.Fulfilled;
        Status = OrderStatuses.Captured;
    }

    public void MarkCancelled(DateTimeOffset cancelledAt)
    {
        CancelledAt = cancelledAt;
        FulfilmentStatus = FulfilmentStatuses.Cancelled;
        Status = OrderStatuses.Cancelled;
    }

    public Refund AddRefund(string payPalRefundId, decimal amount, string currency, string status,
        string idempotencyKey, string? note)
    {
        var refund = new Refund(Id, payPalRefundId, amount, currency, status, idempotencyKey, note);
        _refunds.Add(refund);
        return refund;
    }

    public void UpdateRefundedAmount(decimal totalRefundedAmount)
    {
        RefundedAmount = totalRefundedAmount;
        Status = totalRefundedAmount >= (CapturedAmount ?? 0m) && CapturedAmount.HasValue
            ? OrderStatuses.Refunded
            : OrderStatuses.PartiallyRefunded;
    }

    public void UpdateCaptureStatus(string captureStatus)
    {
        CaptureStatus = captureStatus;
    }
}

