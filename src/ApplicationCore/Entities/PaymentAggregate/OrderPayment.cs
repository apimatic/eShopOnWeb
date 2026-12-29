using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Payment and fulfilment state for an <see cref="OrderAggregate.Order"/>, including the identifiers and statuses
/// PayPal owns (order, authorization, capture). Never holds card details.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string State { get; set; } = PaymentState.AwaitingPayment;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;

    /// <summary>Incremented after a refused authorization so the next attempt uses fresh PayPal request ids.</summary>
    public int AuthorizationAttempt { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? PaymentMethodId { get; set; }          // saved card used, if any
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}
