using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Payment and fulfilment state of one eShop Order (1:1). Holds the identifiers and the last status PayPal
/// reported for the authorization, the capture and (via <see cref="Refunds"/>) the refunds. Never holds card data.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }

    /// <summary>
    /// Random per-payment tag. PayPal accounts can require invoice ids to be unique per transaction and keep request ids
    /// for hours, so ids sent to PayPal embed it: they stay unique across attempts, databases and environments.
    /// </summary>
    public string Nonce { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string BuyerId { get; set; } = string.Empty;
    public string State { get; set; } = PaymentStates.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Incremented only after a definitive decline, so a retry with another card is a new PayPal request.</summary>
    public int AttemptNo { get; set; } = 1;
    public string? PaymentMethodId { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }

    /// <summary>Invoice id of the current attempt, as sent to PayPal.</summary>
    public string? InvoiceId { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public static class PaymentStates
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string PaymentFailed = "PaymentFailed";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Cancelled = "Cancelled";
    public const string RequiresRePayment = "RequiresRePayment";
}
