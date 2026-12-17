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
        PaymentReference = $"ESHOP-{Guid.NewGuid():N}";
    }

    public string BuyerId { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    public OrderPaymentStatus PaymentStatus { get; private set; } = OrderPaymentStatus.AwaitingPayment;
    public OrderFulfilmentStatus FulfilmentStatus { get; private set; } = OrderFulfilmentStatus.NotFulfilled;
    public string PaymentReference { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public string? CaptureCurrency { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public int? PaymentMethodId { get; private set; }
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

    public void EnsurePaymentReference()
    {
        if (string.IsNullOrWhiteSpace(PaymentReference))
        {
            PaymentReference = $"ESHOP-{Guid.NewGuid():N}";
        }
    }

    public void SetPaymentCurrency(string currency)
    {
        Guard.Against.NullOrEmpty(currency, nameof(currency));
        Currency = currency;
    }

    public void RecordPayPalOrder(string payPalOrderId)
    {
        Guard.Against.NullOrEmpty(payPalOrderId, nameof(payPalOrderId));
        PayPalOrderId = payPalOrderId;
    }

    public void MarkAuthorized(string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizedAt,
        DateTimeOffset? expiresAt,
        int? paymentMethodId)
    {
        Guard.Against.NullOrEmpty(payPalOrderId, nameof(payPalOrderId));
        Guard.Against.NullOrEmpty(authorizationId, nameof(authorizationId));
        Guard.Against.NullOrEmpty(authorizationStatus, nameof(authorizationStatus));

        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizedAt = authorizedAt ?? DateTimeOffset.UtcNow;
        AuthorizationExpiresAt = expiresAt;
        PaymentMethodId = paymentMethodId;
        PaymentStatus = OrderPaymentStatus.Authorized;
        PaymentFailureReason = null;
    }

    public void UpdateAuthorization(string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizedAt,
        DateTimeOffset? expiresAt)
    {
        Guard.Against.NullOrEmpty(authorizationId, nameof(authorizationId));
        Guard.Against.NullOrEmpty(authorizationStatus, nameof(authorizationStatus));

        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        if (authorizedAt.HasValue)
        {
            AuthorizedAt = authorizedAt;
        }
        if (expiresAt.HasValue)
        {
            AuthorizationExpiresAt = expiresAt;
        }
    }

    public void UpdateAuthorizationStatus(string authorizationStatus)
    {
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }
    }

    public void MarkFulfilled(string captureId,
        string captureStatus,
        decimal capturedAmount,
        string captureCurrency,
        decimal? payPalFee,
        decimal? netAmount,
        DateTimeOffset fulfilledAt)
    {
        Guard.Against.NullOrEmpty(captureId, nameof(captureId));
        Guard.Against.NullOrEmpty(captureStatus, nameof(captureStatus));
        Guard.Against.NegativeOrZero(capturedAmount, nameof(capturedAmount));
        Guard.Against.NullOrEmpty(captureCurrency, nameof(captureCurrency));

        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        CaptureCurrency = captureCurrency;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        FulfilledAt = fulfilledAt;
        FulfilmentStatus = OrderFulfilmentStatus.Fulfilled;
        PaymentStatus = OrderPaymentStatus.Captured;
        PaymentFailureReason = null;
    }

    public void MarkCancelled(DateTimeOffset cancelledAt, bool hadAuthorization)
    {
        CancelledAt = cancelledAt;
        FulfilmentStatus = OrderFulfilmentStatus.Cancelled;
        PaymentStatus = hadAuthorization ? OrderPaymentStatus.Voided : OrderPaymentStatus.Cancelled;
    }

    public void RecordRefund(decimal amount, decimal totalRefundedAmount, string? captureStatus)
    {
        Guard.Against.NegativeOrZero(amount, nameof(amount));

        RefundedAmount = totalRefundedAmount;
        if (!string.IsNullOrWhiteSpace(captureStatus))
        {
            CaptureStatus = captureStatus;
        }

        var captured = CapturedAmount ?? 0m;
        if (captured > 0m && RefundedAmount >= captured)
        {
            PaymentStatus = OrderPaymentStatus.Refunded;
            CaptureStatus = "REFUNDED";
        }
        else
        {
            PaymentStatus = OrderPaymentStatus.PartiallyRefunded;
            CaptureStatus = "PARTIALLY_REFUNDED";
        }
    }

    public void RecordPaymentFailure(string reason)
    {
        PaymentFailureReason = reason;
    }
}
