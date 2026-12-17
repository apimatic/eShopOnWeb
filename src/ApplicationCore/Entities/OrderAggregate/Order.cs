using System;
using System.Collections.Generic;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum OrderPaymentStatus
{
    AwaitingPayment,
    Authorized,
    Fulfilled,
    Cancelled,
    PartiallyRefunded,
    Refunded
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
        PaymentReference = $"ESHOP{Guid.NewGuid():N}";
    }

    public string BuyerId { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }
    public string PaymentReference { get; private set; } = string.Empty;

    public OrderPaymentStatus PaymentStatus { get; private set; } = OrderPaymentStatus.AwaitingPayment;
    public string? PaymentCurrency { get; private set; }
    public int? PaymentMethodId { get; private set; }
    public string? PaymentIdempotencyKey { get; private set; }
    public string? PaymentFailureReason { get; private set; }

    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizationHonorPeriodExpiresAt { get; private set; }
    public bool AuthorizationReauthorized { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }

    private readonly List<OrderRefund> _refunds = new List<OrderRefund>();
    public IReadOnlyCollection<OrderRefund> Refunds => _refunds.AsReadOnly();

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

    public decimal RemainingRefundableAmount()
    {
        if (!CapturedAmount.HasValue)
        {
            return 0m;
        }

        return Math.Max(0m, CapturedAmount.Value - RefundedAmount);
    }

    public void SetCurrency(string currency)
    {
        PaymentCurrency = currency;
    }

    public void SetPaymentIdempotencyKey(string key)
    {
        PaymentIdempotencyKey = key;
    }

    public void ClearPaymentIdempotencyKey()
    {
        PaymentIdempotencyKey = null;
    }

    public void SetPaymentFailure(string? reason)
    {
        PaymentFailureReason = reason;
    }

    public void MarkAuthorized(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset authorizedAt,
        DateTimeOffset? expiresAt,
        DateTimeOffset? honorPeriodExpiresAt,
        string currency,
        int? paymentMethodId)
    {
        PaymentStatus = OrderPaymentStatus.Authorized;
        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizedAt = authorizedAt;
        AuthorizationExpiresAt = expiresAt;
        AuthorizationHonorPeriodExpiresAt = honorPeriodExpiresAt;
        AuthorizationReauthorized = false;
        PaymentCurrency = currency;
        PaymentMethodId = paymentMethodId;
        PaymentFailureReason = null;
        PaymentIdempotencyKey = null;
    }

    public void MarkReauthorized(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset reauthorizedAt,
        DateTimeOffset? expiresAt,
        DateTimeOffset? honorPeriodExpiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizedAt = reauthorizedAt;
        AuthorizationExpiresAt = expiresAt;
        AuthorizationHonorPeriodExpiresAt = honorPeriodExpiresAt;
        AuthorizationReauthorized = true;
        PaymentStatus = OrderPaymentStatus.Authorized;
    }

    public void MarkFulfilled(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal? payPalFee,
        decimal? netAmount,
        DateTimeOffset fulfilledAt)
    {
        PaymentStatus = OrderPaymentStatus.Fulfilled;
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        FulfilledAt = fulfilledAt;
    }

    public void MarkCancelled(DateTimeOffset cancelledAt)
    {
        PaymentStatus = OrderPaymentStatus.Cancelled;
        CancelledAt = cancelledAt;
    }

    public OrderRefund AddRefund(
        string payPalRefundId,
        decimal amount,
        string status,
        string idempotencyKey,
        string? reason,
        decimal? payPalFee,
        decimal? netAmount,
        DateTimeOffset createdAt)
    {
        var refund = new OrderRefund(Id, payPalRefundId, amount, status, idempotencyKey, reason, payPalFee, netAmount, createdAt);
        _refunds.Add(refund);
        RefundedAmount += amount;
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
}
