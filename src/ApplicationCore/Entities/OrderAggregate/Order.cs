using System;
using System.Collections.Generic;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum PaymentStatus
{
    AwaitingPayment,
    Authorized,
    Captured,
    PartiallyRefunded,
    Refunded,
    Voided,
    Failed
}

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
        PaymentStatus = PaymentStatus.AwaitingPayment;
    }

    public string BuyerId { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    public PaymentStatus PaymentStatus { get; private set; } = PaymentStatus.AwaitingPayment;
    public string? PaymentCurrency { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? PayPalInvoiceId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? PayPalCaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFeeAmount { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public int? PaymentMethodId { get; private set; }
    public DateTimeOffset? PaidAt { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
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

    public void SetPayPalOrderId(string payPalOrderId)
    {
        PayPalOrderId = payPalOrderId;
    }

    public void SetPayPalInvoiceId(string invoiceId)
    {
        PayPalInvoiceId = invoiceId;
    }

    public void RecordAuthorization(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? createdAt,
        DateTimeOffset? expiresAt,
        string currency,
        int? paymentMethodId)
    {
        PayPalOrderId = payPalOrderId;
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationCreatedAt = createdAt;
        AuthorizationExpiresAt = expiresAt;
        PaymentCurrency = currency;
        PaymentMethodId = paymentMethodId;
        PaymentStatus = PaymentStatus.Authorized;
        PaidAt = DateTimeOffset.UtcNow;
        PaymentFailureReason = null;
    }

    public void RecordReauthorization(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? createdAt,
        DateTimeOffset? expiresAt)
    {
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        if (createdAt.HasValue)
        {
            AuthorizationCreatedAt = createdAt;
        }
        AuthorizationExpiresAt = expiresAt;
        PaymentStatus = PaymentStatus.Authorized;
    }

    public void RecordAuthorizationStatus(string authorizationStatus, DateTimeOffset? expiresAt = null)
    {
        AuthorizationStatus = authorizationStatus;
        if (expiresAt.HasValue)
        {
            AuthorizationExpiresAt = expiresAt;
        }
    }

    public void RecordCapture(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal? paypalFee,
        decimal? netAmount,
        string currency)
    {
        PayPalCaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFeeAmount = paypalFee;
        NetAmount = netAmount;
        PaymentCurrency = currency;
        PaymentStatus = PaymentStatus.Captured;
        FulfilledAt = DateTimeOffset.UtcNow;
    }

    public void RecordVoid(string authorizationStatus)
    {
        AuthorizationStatus = authorizationStatus;
        PaymentStatus = PaymentStatus.Voided;
        CancelledAt = DateTimeOffset.UtcNow;
    }

    public void RecordRefund(decimal totalRefundedAmount)
    {
        RefundedAmount = totalRefundedAmount;
        if (CapturedAmount.HasValue && totalRefundedAmount >= CapturedAmount.Value)
        {
            PaymentStatus = PaymentStatus.Refunded;
        }
        else
        {
            PaymentStatus = PaymentStatus.PartiallyRefunded;
        }
    }

    public void RecordPaymentFailure(string reason)
    {
        PaymentFailureReason = reason;
        if (PaymentStatus == PaymentStatus.AwaitingPayment)
        {
            PaymentStatus = PaymentStatus.Failed;
        }
    }

    public void ResetToAwaitingPayment()
    {
        PaymentStatus = PaymentStatus.AwaitingPayment;
        PaymentFailureReason = null;
    }
}
