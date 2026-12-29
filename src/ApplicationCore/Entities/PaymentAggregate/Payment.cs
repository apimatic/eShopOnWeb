using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The payment of one order: the PayPal-owned state (order, authorization, capture, refunds) that later
/// requests need in order to act. Never holds card numbers, expiry or CVV.
/// </summary>
public class Payment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string Currency { get; set; } = "";
    /// <summary>Order total the hold was requested for.</summary>
    public decimal Amount { get; set; }

    /// <summary>Unique invoice id sent to PayPal (accounts may require invoice ids to be unique per transaction).</summary>
    public string InvoiceId { get; set; } = "";
    public string? PayPalOrderId { get; set; }

    // Authorization (the hold)
    public int AuthorizeAttempt { get; set; }
    /// <summary>True while an authorize attempt's outcome is not yet known (replay with the same key).</summary>
    public bool AuthorizeAttemptOpen { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public int ReauthorizeCount { get; set; }

    // Safe description of the card used
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

    // Capture
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    /// <summary>Caller supplied idempotency key.</summary>
    public string IdempotencyKey { get; set; } = "";
    public int Attempt { get; set; }
    public decimal Amount { get; set; }
    /// <summary>Requested = outcome unknown / not yet answered; otherwise the PayPal refund status.</summary>
    public string Status { get; set; } = RefundStates.Requested;
    public string? PayPalRefundId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public bool CountsAgainstCapture =>
        Status != RefundStates.Failed && Status != RefundStates.Cancelled;
}

public static class RefundStates
{
    public const string Requested = "REQUESTED";
    public const string Failed = "FAILED";
    public const string Cancelled = "CANCELLED";
}

/// <summary>
/// A card the shopper saved: ownership registry for PayPal vault tokens. Holds only the token id and a safe
/// description (brand, last digits, expiry) - never the card number or CVV. PayPal's vault listing lags behind
/// writes, so this registry (with tombstones for deletes) is what makes a save/delete visible immediately.
/// </summary>
public class SavedCard : BaseEntity
{
    public string ShopperId { get; set; } = "";
    public string PayPalTokenId { get; set; } = "";
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
