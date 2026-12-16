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
    public string PaymentStatus { get; private set; } = PaymentStatuses.AwaitingPayment;
    public string? Currency { get; private set; }
    public string? InvoiceId { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public int? SavedPaymentMethodId { get; private set; }
    public DateTimeOffset? PaidAt { get; private set; }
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

    public decimal Total()
    {
        var total = 0m;
        foreach (var item in _orderItems)
        {
            total += item.UnitPrice * item.Units;
        }
        return total;
    }

    public void SetPaymentCurrency(string currency)
    {
        Guard.Against.NullOrWhiteSpace(currency, nameof(currency));
        Currency = currency;
    }

    public void SetInvoiceId(string invoiceId)
    {
        Guard.Against.NullOrWhiteSpace(invoiceId, nameof(invoiceId));
        InvoiceId = invoiceId;
    }

    public void RecordPayPalOrderId(string payPalOrderId)
    {
        Guard.Against.NullOrWhiteSpace(payPalOrderId, nameof(payPalOrderId));
        PayPalOrderId = payPalOrderId;
    }

    public void MarkAuthorized(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationExpiresAt,
        int? savedPaymentMethodId)
    {
        Guard.Against.NullOrWhiteSpace(payPalOrderId, nameof(payPalOrderId));
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));

        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = string.IsNullOrWhiteSpace(authorizationStatus) ? "CREATED" : authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
        SavedPaymentMethodId = savedPaymentMethodId;
        Status = OrderStatuses.Authorized;
        PaymentStatus = PaymentStatuses.Authorized;
        PaidAt = DateTimeOffset.UtcNow;
    }

    public void UpdateAuthorization(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationExpiresAt)
    {
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));

        AuthorizationId = authorizationId;
        AuthorizationStatus = string.IsNullOrWhiteSpace(authorizationStatus) ? AuthorizationStatus : authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
    }

    public void MarkFulfilled(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal? payPalFee,
        decimal? netAmount,
        DateTimeOffset fulfilledAt)
    {
        Guard.Against.NullOrWhiteSpace(captureId, nameof(captureId));

        CaptureId = captureId;
        CaptureStatus = string.IsNullOrWhiteSpace(captureStatus) ? "COMPLETED" : captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        Status = OrderStatuses.Fulfilled;
        PaymentStatus = PaymentStatuses.Captured;
        FulfilledAt = fulfilledAt;
    }

    public void MarkCancelled(DateTimeOffset cancelledAt)
    {
        Status = OrderStatuses.Cancelled;
        PaymentStatus = PaymentStatuses.Cancelled;
        CancelledAt = cancelledAt;
        if (!string.IsNullOrWhiteSpace(AuthorizationId))
        {
            AuthorizationStatus = "VOIDED";
        }
    }

    public void ApplyRefund(decimal amount, string? captureStatus)
    {
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount));

        RefundedAmount = decimal.Round(RefundedAmount + amount, 2, MidpointRounding.AwayFromZero);
        var captured = CapturedAmount ?? Total();
        if (captured > 0 && RefundedAmount >= decimal.Round(captured, 2, MidpointRounding.AwayFromZero))
        {
            PaymentStatus = PaymentStatuses.Refunded;
            CaptureStatus = "REFUNDED";
        }
        else
        {
            PaymentStatus = PaymentStatuses.PartiallyRefunded;
            CaptureStatus = "PARTIALLY_REFUNDED";
        }

        if (!string.IsNullOrWhiteSpace(captureStatus) && captureStatus is "FAILED" or "CANCELLED")
        {
            CaptureStatus = captureStatus;
        }
    }
}

public static class OrderStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Fulfilled = "Fulfilled";
    public const string Cancelled = "Cancelled";
}

public static class PaymentStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Cancelled = "Cancelled";
}
