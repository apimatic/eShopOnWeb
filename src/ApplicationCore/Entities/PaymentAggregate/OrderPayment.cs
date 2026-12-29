using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The state PayPal owns for one eShop order: hold (authorization), capture and refunds.
/// Only PayPal ids, statuses and amounts are kept here - never card details.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }

    /// <summary>Random per-payment token mixed into every PayPal request id, so ids never collide with another database or deployment
    /// using the same PayPal account.</summary>
    public string RequestKey { get; set; } = Guid.NewGuid().ToString("N");
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Incremented after a definitive authorization failure so a corrected card gets fresh PayPal request ids.</summary>
    public int Attempt { get; set; }

    public string? PayPalOrderId { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }

    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public DateTimeOffset? VoidedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    /// <summary>The caller-supplied idempotency key (scoped to the order).</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
