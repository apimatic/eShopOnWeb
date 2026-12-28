using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Payment and fulfilment state of one eShop order, plus a copy of the state PayPal owns
/// (ids and statuses of the order, authorization, capture and refunds). Never holds card details.
/// </summary>
public class Payment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public Order? Order { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public PaymentState State { get; set; } = PaymentState.AwaitingPayment;
    /// <summary>Number of definitively failed pay attempts; part of the PayPal request id so a new card is not met with a cached failure.</summary>
    public int Attempt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    // Card used (safe description only)
    public int? SavedPaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

    // PayPal order
    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    // PayPal authorization
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }

    // PayPal capture
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();

    public decimal RefundedAmount => Refunds
        .Where(r => r.Status != "FAILED" && r.Status != "CANCELLED")
        .Sum(r => r.Amount);
}
