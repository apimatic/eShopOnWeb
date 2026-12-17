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
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.UtcNow;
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

    private readonly List<OrderRefund> _refunds = new List<OrderRefund>();
    public IReadOnlyCollection<OrderRefund> Refunds => _refunds.AsReadOnly();

    public OrderPaymentStatus PaymentStatus { get; private set; } = OrderPaymentStatus.AwaitingPayment;
    public OrderFulfilmentStatus FulfilmentStatus { get; private set; } = OrderFulfilmentStatus.NotFulfilled;
    public string? Currency { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? InvoiceId { get; private set; }
    public string? PaymentMethodType { get; private set; }
    public int? PaymentMethodId { get; private set; }
    public string? CardLast4 { get; private set; }
    public string? CardBrand { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public decimal? AuthorizedAmount { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? PaidAt { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public DateTimeOffset? RefundedAt { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public string? PaymentIdempotencyKey { get; private set; }
    public string? CaptureIdempotencyKey { get; private set; }
    public string? VoidIdempotencyKey { get; private set; }

    public decimal RefundableAmount => Math.Max(0m, (CapturedAmount ?? 0m) - RefundedAmount);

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

    public void BeginPaymentAttempt(string payPalOrderId, string invoiceId, string currency, string paymentIdempotencyKey)
    {
        PayPalOrderId = payPalOrderId;
        InvoiceId = invoiceId;
        Currency = currency;
        PaymentIdempotencyKey = paymentIdempotencyKey;
    }

    public void ClearPaymentAttempt()
    {
        PayPalOrderId = null;
        InvoiceId = null;
        PaymentIdempotencyKey = null;
    }

    public void RecordAuthorization(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        decimal authorizedAmount,
        string paymentMethodType,
        int? paymentMethodId,
        string? cardLast4,
        string? cardBrand,
        DateTimeOffset paidAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        AuthorizedAmount = authorizedAmount;
        PaymentMethodType = paymentMethodType;
        PaymentMethodId = paymentMethodId;
        CardLast4 = cardLast4;
        CardBrand = cardBrand;
        PaidAt = paidAt;
        PaymentStatus = OrderPaymentStatus.Authorized;
    }

    public void RecordReauthorization(string authorizationId, string authorizationStatus, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
    }

    public void RecordCapture(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal paypalFee,
        decimal netAmount,
        DateTimeOffset fulfilledAt)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        FulfilledAt = fulfilledAt;
        FulfilmentStatus = OrderFulfilmentStatus.Fulfilled;
        PaymentStatus = OrderPaymentStatus.Captured;
    }

    public void RecordFulfilment(DateTimeOffset fulfilledAt)
    {
        FulfilledAt = fulfilledAt;
        FulfilmentStatus = OrderFulfilmentStatus.Fulfilled;
    }

    public void RecordCancellation(string? authorizationStatus, DateTimeOffset cancelledAt)
    {
        if (!string.IsNullOrEmpty(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }
        CancelledAt = cancelledAt;
        FulfilmentStatus = OrderFulfilmentStatus.Cancelled;
        PaymentStatus = OrderPaymentStatus.Cancelled;
    }

    public OrderRefund RecordRefund(
        string refundId,
        string idempotencyKey,
        decimal amount,
        string currency,
        string status,
        DateTimeOffset createdAt)
    {
        var refund = new OrderRefund(Id, refundId, idempotencyKey, amount, currency, status, createdAt);
        _refunds.Add(refund);
        RefundedAmount += amount;
        RefundedAt = createdAt;
        if (CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value)
        {
            PaymentStatus = OrderPaymentStatus.Refunded;
        }
        else
        {
            PaymentStatus = OrderPaymentStatus.PartiallyRefunded;
        }
        return refund;
    }

    public void SetCaptureIdempotencyKey(string key)
    {
        CaptureIdempotencyKey = key;
    }

    public void SetVoidIdempotencyKey(string key)
    {
        VoidIdempotencyKey = key;
    }
}
