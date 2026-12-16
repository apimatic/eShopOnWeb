using System;
using System.Collections.Generic;
using System.Linq;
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

    public OrderStatus Status { get; private set; } = OrderStatus.AwaitingPayment;
    public string? Currency { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public DateTimeOffset? ReauthorizedAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public string? PaymentCardBrand { get; private set; }
    public string? PaymentCardLast4 { get; private set; }
    public int? SavedPaymentMethodId { get; private set; }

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

    public decimal RefundableAmount()
    {
        if (!CapturedAmount.HasValue) return 0m;
        var refundable = CapturedAmount.Value - RefundedAmount;
        return refundable > 0m ? refundable : 0m;
    }

    public void SetCurrency(string currency)
    {
        if (!string.IsNullOrWhiteSpace(currency))
        {
            Currency = currency;
        }
    }

    public void MarkAuthorized(
        string paypalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? expiresAt,
        string currency,
        string? cardBrand,
        string? cardLast4,
        int? savedPaymentMethodId)
    {
        PayPalOrderId = paypalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        Currency = currency;
        PaymentCardBrand = cardBrand;
        PaymentCardLast4 = cardLast4;
        SavedPaymentMethodId = savedPaymentMethodId;
        Status = OrderStatus.Authorized;
        AuthorizedAt = DateTimeOffset.UtcNow;
        ReauthorizedAt = null;
    }

    public void UpdateAuthorizationAfterReauthorize(string authorizationId, string authorizationStatus, DateTimeOffset? expiresAt)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = expiresAt;
        ReauthorizedAt = DateTimeOffset.UtcNow;
    }

    public void MarkFulfilled(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal? paypalFee,
        decimal? netAmount,
        string? currency)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = paypalFee;
        NetAmount = netAmount;
        if (!string.IsNullOrWhiteSpace(currency))
        {
            Currency = currency;
        }
        Status = OrderStatus.Fulfilled;
        FulfilledAt = DateTimeOffset.UtcNow;
    }

    public void MarkCancelled()
    {
        Status = OrderStatus.Cancelled;
        if (!string.IsNullOrWhiteSpace(AuthorizationId))
        {
            AuthorizationStatus = "VOIDED";
        }
        CancelledAt = DateTimeOffset.UtcNow;
    }

    public void AddRefund(PaymentRefund refund)
    {
        _refunds.Add(refund);
        RefundedAmount = _refunds
            .Where(r => !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.Amount);

        if (CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value)
        {
            Status = OrderStatus.Refunded;
        }
        else if (RefundedAmount > 0m)
        {
            Status = OrderStatus.PartiallyRefunded;
        }
    }
}
