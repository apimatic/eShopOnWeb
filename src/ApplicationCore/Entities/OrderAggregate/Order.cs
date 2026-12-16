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
    public string PaymentStatus { get; private set; } = OrderStatuses.AwaitingPayment;
    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public string? CaptureCurrency { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public int? PaymentMethodId { get; private set; }
    public string? PaymentMethodType { get; private set; }
    public string? PaymentInvoiceId { get; private set; }
    public string? PaymentCustomId { get; private set; }

    public void SetPayPalOrderId(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
    }

    public void SetPaymentReferences(string invoiceId, string customId)
    {
        PaymentInvoiceId = invoiceId;
        PaymentCustomId = customId;
    }

    public void SetPaymentAuthorized(
        string authorizationId,
        string? authorizationStatus,
        DateTimeOffset? authorizationExpiresAt,
        DateTimeOffset authorizedAt,
        int? paymentMethodId,
        string paymentMethodType)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
        AuthorizedAt = authorizedAt;
        PaymentMethodId = paymentMethodId;
        PaymentMethodType = paymentMethodType;
        Status = OrderStatuses.Authorized;
        PaymentStatus = OrderStatuses.Authorized;
    }

    public void SetPaymentReauthorized(
        string authorizationId,
        string? authorizationStatus,
        DateTimeOffset? authorizationExpiresAt,
        DateTimeOffset authorizedAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
        AuthorizedAt = authorizedAt;
    }

    public void SetPaymentCaptured(
        string captureId,
        string? captureStatus,
        decimal capturedAmount,
        string currency,
        decimal? payPalFee,
        decimal? netAmount,
        DateTimeOffset fulfilledAt)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        CaptureCurrency = currency;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        FulfilledAt = fulfilledAt;
        Status = OrderStatuses.Fulfilled;
        PaymentStatus = OrderStatuses.Captured;
        AuthorizationStatus = OrderStatuses.CapturedAuthorization;
    }

    public void SetPaymentVoided(string? authorizationStatus, DateTimeOffset cancelledAt)
    {
        AuthorizationStatus = authorizationStatus;
        CancelledAt = cancelledAt;
        Status = OrderStatuses.Cancelled;
        PaymentStatus = OrderStatuses.Cancelled;
    }

    public void MarkCancelled(DateTimeOffset cancelledAt)
    {
        CancelledAt = cancelledAt;
        Status = OrderStatuses.Cancelled;
        PaymentStatus = OrderStatuses.Cancelled;
    }

    public void ApplyRefund(decimal amount, decimal remainingAfterRefund, DateTimeOffset refundedAt)
    {
        RefundedAmount += amount;
        CaptureStatus = remainingAfterRefund <= 0.0001m
            ? OrderStatuses.RefundedCapture
            : OrderStatuses.PartiallyRefundedCapture;
        PaymentStatus = remainingAfterRefund <= 0.0001m
            ? OrderStatuses.Refunded
            : OrderStatuses.PartiallyRefunded;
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
