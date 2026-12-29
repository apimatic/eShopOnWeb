using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The payment of one order: the state PayPal owns (ids and current statuses of the hold, the capture and the refunds)
/// so later requests can act on it. Never holds card details.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    /// <summary>Opaque random key scoping every PayPal request id / invoice id of this payment.</summary>
    public string PaymentKey { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    public string? SavedCardId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    /// <summary>Increments after each definitive (non-ambiguous) payment failure; keys the PayPal request ids.</summary>
    public int PaymentAttempt { get; set; }
    public int RenewalCount { get; set; }
    public decimal RefundedAmount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
