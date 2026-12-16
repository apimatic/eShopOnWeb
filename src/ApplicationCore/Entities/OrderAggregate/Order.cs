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
        PaymentStatus = OrderPaymentStatus.AwaitingPayment;
    }

    public string BuyerId { get; private set; }
    public DateTimeOffset OrderDate { get; private set; } = DateTimeOffset.Now;
    public Address ShipToAddress { get; private set; }

    public OrderPaymentStatus PaymentStatus { get; private set; } = OrderPaymentStatus.AwaitingPayment;
    public string? Currency { get; private set; }
    public DateTimeOffset? PaymentAuthorizedAt { get; private set; }
    public DateTimeOffset? FulfilledAt { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public string? PayPalOrderId { get; private set; }
    public string? InvoiceId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public bool AuthorizationReauthorized { get; private set; }
    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public decimal RefundedAmount { get; private set; }
    public int? PaymentMethodId { get; private set; }
    public string? CardBrand { get; private set; }
    public string? CardLast4 { get; private set; }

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

    public bool IsFulfilled => FulfilledAt.HasValue;
    public bool IsCancelled => CancelledAt.HasValue;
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

    public void SetInvoiceId(string invoiceId)
    {
        InvoiceId = invoiceId;
    }

    public void AuthorizePayment(
        string payPalOrderId,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationExpiresAt,
        string currency,
        int? paymentMethodId,
        string? cardBrand,
        string? cardLast4)
    {
        PayPalOrderId = payPalOrderId;
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
        Currency = currency;
        PaymentMethodId = paymentMethodId;
        CardBrand = cardBrand;
        CardLast4 = cardLast4;
        PaymentStatus = OrderPaymentStatus.Authorized;
        PaymentAuthorizedAt = DateTimeOffset.UtcNow;
    }

    public void UpdateAuthorization(
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset? authorizationExpiresAt,
        bool reauthorized)
    {
        AuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizationExpiresAt = authorizationExpiresAt;
        if (reauthorized)
        {
            AuthorizationReauthorized = true;
        }
    }

    public void UpdateAuthorizationStatus(string authorizationStatus)
    {
        AuthorizationStatus = authorizationStatus;
    }

    public void CapturePayment(
        string captureId,
        string captureStatus,
        decimal capturedAmount,
        decimal payPalFee,
        decimal netAmount,
        string currency)
    {
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        Currency = currency;
        CapturedAt = DateTimeOffset.UtcNow;
        PaymentStatus = OrderPaymentStatus.Captured;
        if (!string.IsNullOrEmpty(AuthorizationId))
        {
            AuthorizationStatus = "CAPTURED";
        }
    }

    public void MarkFulfilled()
    {
        FulfilledAt = DateTimeOffset.UtcNow;
    }

    public void CancelPayment()
    {
        CancelledAt = DateTimeOffset.UtcNow;
        PaymentStatus = OrderPaymentStatus.Cancelled;
        if (!string.IsNullOrEmpty(AuthorizationId))
        {
            AuthorizationStatus = "VOIDED";
        }
    }

    public void RecordRefund(PaymentRefund refund)
    {
        if (_refunds.Any(r => ReferenceEquals(r, refund) || (r.Id != 0 && r.Id == refund.Id)))
        {
            return;
        }

        _refunds.Add(refund);
        RefundedAmount += refund.Amount;
        if (CapturedAmount.HasValue && RefundedAmount >= CapturedAmount.Value)
        {
            PaymentStatus = OrderPaymentStatus.Refunded;
        }
        else
        {
            PaymentStatus = OrderPaymentStatus.PartiallyRefunded;
        }
    }
}
