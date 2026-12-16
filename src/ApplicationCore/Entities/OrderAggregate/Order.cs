using System;
using System.Collections.Generic;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum OrderStatus
{
    AwaitingPayment,
    Authorized,
    Fulfilled,
    Cancelled
}

public enum PaymentStatus
{
    Pending,
    Authorized,
    Captured,
    Cancelled,
    PartiallyRefunded,
    Refunded,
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
    }

    public string BuyerId { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    public OrderStatus Status { get; private set; } = OrderStatus.AwaitingPayment;
    public PaymentStatus PaymentStatus { get; private set; } = PaymentStatus.Pending;
    public string Currency { get; private set; } = string.Empty;

    public string? PaymentAttemptKey { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public int? PaymentMethodId { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public DateTimeOffset PaymentUpdatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public string? LastPaymentError { get; private set; }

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

    private readonly List<PaymentRefund> _refunds = new List<PaymentRefund>();
    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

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
        return Math.Max(0m, (CapturedAmount ?? 0m) - RefundedAmount);
    }

    public void SetCurrency(string currency)
    {
        Guard.Against.NullOrEmpty(currency, nameof(currency));
        Currency = currency;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void BeginPaymentAttempt(string attemptKey)
    {
        Guard.Against.NullOrEmpty(attemptKey, nameof(attemptKey));
        PaymentAttemptKey = attemptKey;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void ClearPaymentAttempt()
    {
        PaymentAttemptKey = null;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkAuthorized(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationExpiresAt,
        string currency,
        int? paymentMethodId)
    {
        Guard.Against.NullOrEmpty(payPalOrderId, nameof(payPalOrderId));
        Guard.Against.NullOrEmpty(authorizationId, nameof(authorizationId));
        Guard.Against.NullOrEmpty(authorizationStatus, nameof(authorizationStatus));
        Guard.Against.NullOrEmpty(currency, nameof(currency));

        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
        AuthorizedAt = DateTimeOffset.UtcNow;
        Currency = currency;
        PaymentMethodId = paymentMethodId;
        Status = OrderStatus.Authorized;
        PaymentStatus = PaymentStatus.Authorized;
        PaymentAttemptKey = null;
        LastPaymentError = null;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void UpdateAuthorization(string authorizationId, string authorizationStatus, DateTimeOffset? authorizationExpiresAt, bool renewed = false)
    {
        if (!string.IsNullOrWhiteSpace(authorizationId))
        {
            AuthorizationId = authorizationId;
        }
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
        if (renewed)
        {
            AuthorizedAt = DateTimeOffset.UtcNow;
        }
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkFulfilled(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal? paypalFee,
        decimal? netAmount,
        DateTimeOffset capturedAt)
    {
        Guard.Against.NullOrEmpty(captureId, nameof(captureId));
        Guard.Against.NullOrEmpty(captureStatus, nameof(captureStatus));

        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        CapturedAt = capturedAt;
        FulfilledAt = DateTimeOffset.UtcNow;
        Status = OrderStatus.Fulfilled;
        PaymentStatus = PaymentStatus.Captured;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkCancelled()
    {
        Status = OrderStatus.Cancelled;
        PaymentStatus = PaymentStatus.Cancelled;
        if (!string.IsNullOrWhiteSpace(AuthorizationId))
        {
            AuthorizationStatus = "VOIDED";
        }
        CancelledAt = DateTimeOffset.UtcNow;
        PaymentAttemptKey = null;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkPaymentFailed(string message)
    {
        LastPaymentError = message;
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
    }

    public PaymentRefund AddRefund(
        string paypalRefundId,
        decimal amount,
        string currency,
        string status,
        string idempotencyKey,
        string? note)
    {
        Guard.Against.NullOrEmpty(paypalRefundId, nameof(paypalRefundId));
        Guard.Against.NullOrEmpty(currency, nameof(currency));
        Guard.Against.NullOrEmpty(status, nameof(status));
        Guard.Against.NullOrEmpty(idempotencyKey, nameof(idempotencyKey));

        var refund = new PaymentRefund(Id, paypalRefundId, amount, currency, status, idempotencyKey, note);
        _refunds.Add(refund);
        RefundedAmount += amount;
        PaymentStatus = RefundedAmount >= (CapturedAmount ?? 0m)
            ? PaymentStatus.Refunded
            : PaymentStatus.PartiallyRefunded;
        if (CaptureStatus == "COMPLETED")
        {
            CaptureStatus = PaymentStatus == PaymentStatus.Refunded ? "REFUNDED" : "PARTIALLY_REFUNDED";
        }
        PaymentUpdatedAt = DateTimeOffset.UtcNow;
        return refund;
    }
}
