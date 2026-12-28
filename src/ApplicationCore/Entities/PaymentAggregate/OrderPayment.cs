using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Payment + fulfilment state of one Order, including the identifiers and statuses PayPal owns
/// (order, authorization, capture, refunds). Never holds card details.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    private readonly List<PaymentRefund> _refunds = new();

#pragma warning disable CS8618 // Required by Entity Framework
    private OrderPayment() { }
#pragma warning restore CS8618

    public OrderPayment(int orderId, string buyerId, decimal amount, string currency)
    {
        OrderId = orderId;
        BuyerId = buyerId;
        Amount = amount;
        Currency = currency;
        State = OrderState.AwaitingPayment;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public int OrderId { get; private set; }
    public string BuyerId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public OrderState State { get; set; }
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Number of definitively rejected authorization attempts; part of the PayPal request id.</summary>
    public int AuthAttempts { get; set; }
    /// <summary>Safe description of the instrument used (e.g. "Visa ending 1111").</summary>
    public string? PaymentInstrument { get; set; }
    public string? PaymentMethodId { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public void AddRefund(PaymentRefund refund) => _refunds.Add(refund);

    /// <summary>Sum of refunds that count against the captured amount (anything not failed/cancelled).</summary>
    public decimal RefundedOrPendingAmount()
        => _refunds.Where(r => r.CountsAgainstCapture()).Sum(r => r.Amount);
}
