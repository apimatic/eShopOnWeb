using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>Payment/fulfilment state of one order, plus the PayPal-owned ids and statuses needed to act on it later.</summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = PaymentStatuses.AwaitingPayment;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    /// <summary>Number of definitively failed payment attempts; part of the PayPal request ids.</summary>
    public int Attempt { get; set; }
    public int ReauthCount { get; set; }
    public string? FailureReason { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? AuthorizedAt { get; set; }

    /// <summary>Stable per payment row and unique over time; used in PayPal request ids and invoice ids so they never collide (e.g. after a database reset).</summary>
    public string Ref => $"{OrderId}-{CreatedAt.UtcTicks:x}";

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public static class PaymentStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Fulfilled = "Fulfilled";
    public const string Cancelled = "Cancelled";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
}
