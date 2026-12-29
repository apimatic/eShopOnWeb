using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public enum PaymentState
{
    /// <summary>A PayPal order may exist, but there is no authorization yet.</summary>
    Pending = 0,
    Authorized = 1,
    Captured = 2,
    Voided = 3,
    /// <summary>A call to PayPal ended without a known outcome; the next request re-reads PayPal first.</summary>
    Unknown = 4
}

/// <summary>
/// The PayPal side of an order: what PayPal holds, took and returned. Never contains card data.
/// </summary>
public class Payment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    /// <summary>Random per payment; part of every PayPal-Request-Id so ids stay unique across databases and environments.</summary>
    public string KeySalt { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public PaymentState State { get; set; }

    /// <summary>Increments after a failed authorization so a retry creates a fresh PayPal order.</summary>
    public int Attempt { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? PaymentMethodId { get; set; }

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

    public string? VoidStatus { get; set; }
    public string? LastDebugId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    /// <summary>Caller-supplied idempotency key (unique per order).</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public string PayPalRequestId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string? RefundId { get; set; }
    /// <summary>PayPal status, or "REQUESTED" while no answer has been recorded yet.</summary>
    public string Status { get; set; } = "REQUESTED";
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
