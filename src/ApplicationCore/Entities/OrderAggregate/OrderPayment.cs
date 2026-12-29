using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public enum OrderPaymentStatus
{
    AwaitingPayment = 0,
    Authorized = 1,
    Fulfilled = 2,
    Cancelled = 3,
    PartiallyRefunded = 4,
    Refunded = 5
}

/// <summary>
/// Payment and fulfilment state of an <see cref="Order"/> (1:1). Holds the identifiers and statuses
/// PayPal owns so any later request can act on them. Never holds card numbers, expiry or CVC.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public OrderPaymentStatus Status { get; set; } = OrderPaymentStatus.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Random per payment record; part of every PayPal request id so ids never collide across databases or resets.</summary>
    public string RequestKey { get; set; } = Guid.NewGuid().ToString("N")[..16];

    /// <summary>Number of replaced or refused payment attempts; part of PayPal request ids.</summary>
    public int FailedAttempts { get; set; }
    public string? PayPalOrderId { get; set; }

    // Safe description of the card used (never the number)
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }
    public bool PaidWithSavedCard { get; set; }
    public string? SavedCardId { get; set; }

    // The hold
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    // The money taken
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public DateTimeOffset? VoidedAt { get; set; }

    public List<OrderRefund> Refunds { get; set; } = new();

    public decimal RefundedAmount() =>
        Refunds.Where(r => r.Status != "FAILED" && r.Status != "CANCELLED").Sum(r => r.Amount);
}

public class OrderRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    /// <summary>Caller supplied idempotency key (scoped to the order).</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public string PayPalRefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
