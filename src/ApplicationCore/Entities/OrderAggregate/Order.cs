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
        PaymentKey = Guid.NewGuid().ToString("N");
        PaymentAttemptKey = Guid.NewGuid().ToString("N");
        Status = OrderStatus.AwaitingPayment;
    }

    public string BuyerId { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }
    public OrderStatus Status { get; private set; }

    public string PaymentKey { get; private set; } = Guid.NewGuid().ToString("N");
    public string PaymentAttemptKey { get; private set; } = Guid.NewGuid().ToString("N");
    public int CaptureAttempt { get; private set; }

    public string? PaymentCurrency { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? PayPalAuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public decimal? AuthorizedAmount { get; private set; }
    public string? PaymentCardBrand { get; private set; }
    public string? PaymentCardLast4 { get; private set; }
    public int? SavedPaymentMethodId { get; private set; }

    public string? PayPalCaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }
    public decimal RefundedAmount { get; private set; }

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
        var captured = CapturedAmount ?? 0m;
        return Math.Max(0m, captured - RefundedAmount);
    }

    public void RotatePaymentAttemptKey()
    {
        PaymentAttemptKey = Guid.NewGuid().ToString("N");
    }

    public void SetCurrency(string currency)
    {
        if (string.IsNullOrWhiteSpace(PaymentCurrency) && !string.IsNullOrWhiteSpace(currency))
        {
            PaymentCurrency = currency;
        }
    }

    public void MarkAuthorized(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        decimal authorizedAmount,
        string currency,
        DateTimeOffset? expiresAt,
        string? cardBrand,
        string? cardLast4,
        int? savedPaymentMethodId)
    {
        Guard.Against.NullOrEmpty(payPalOrderId, nameof(payPalOrderId));
        Guard.Against.NullOrEmpty(authorizationId, nameof(authorizationId));
        Guard.Against.NullOrEmpty(currency, nameof(currency));

        PayPalOrderId = payPalOrderId;
        PayPalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizedAmount = authorizedAmount;
        PaymentCurrency = currency;
        AuthorizationExpiresAt = expiresAt;
        PaymentCardBrand = cardBrand;
        PaymentCardLast4 = cardLast4;
        SavedPaymentMethodId = savedPaymentMethodId;
        Status = OrderStatus.Authorized;
    }

    public void UpdateAuthorizationStatus(string authorizationStatus)
    {
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }
    }

    public void MarkReauthorized(
        string authorizationId,
        string authorizationStatus,
        decimal authorizedAmount,
        DateTimeOffset? expiresAt)
    {
        if (!string.IsNullOrWhiteSpace(authorizationId))
        {
            PayPalAuthorizationId = authorizationId;
        }

        AuthorizationStatus = authorizationStatus;
        AuthorizedAmount = authorizedAmount;
        AuthorizationExpiresAt = expiresAt;
    }

    public void IncrementCaptureAttempt()
    {
        CaptureAttempt++;
    }

    public void UpdateCaptureStatus(string? captureId, string? captureStatus)
    {
        if (!string.IsNullOrWhiteSpace(captureId))
        {
            PayPalCaptureId = captureId;
        }

        if (!string.IsNullOrWhiteSpace(captureStatus))
        {
            CaptureStatus = captureStatus;
        }
    }

    public void MarkCancelled(string? authorizationStatus)
    {
        if (!string.IsNullOrWhiteSpace(authorizationStatus))
        {
            AuthorizationStatus = authorizationStatus;
        }

        Status = OrderStatus.Cancelled;
    }

    public void MarkFulfilled(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal payPalFee,
        decimal netAmount,
        string currency,
        DateTimeOffset? capturedAt)
    {
        Guard.Against.NullOrEmpty(captureId, nameof(captureId));
        Guard.Against.NullOrEmpty(currency, nameof(currency));

        PayPalCaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        PaymentCurrency = currency;
        CapturedAt = capturedAt;
        Status = OrderStatus.Fulfilled;
    }

    public void ApplyRefund(decimal amount)
    {
        Guard.Against.NegativeOrZero(amount, nameof(amount));
        RefundedAmount += amount;

        if (CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value)
        {
            Status = OrderStatus.Refunded;
        }
        else
        {
            Status = OrderStatus.PartiallyRefunded;
        }
    }
}
