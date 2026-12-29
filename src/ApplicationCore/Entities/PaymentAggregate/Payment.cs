using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// PayPal-side state of one eShop order: ids and last known statuses for the order,
/// the authorization (hold), the capture and its fee breakdown. Never holds card data.
/// </summary>
public class Payment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }
    /// <summary>Makes PayPal invoice ids unique on the merchant account (PayPal rejects a reused invoice id).</summary>
    public string InvoiceNonce { get; set; } = Guid.NewGuid().ToString("N")[..8];
    /// <summary>Number of definitively refused authorization attempts; part of the PayPal request ids.</summary>
    public int AuthorizeAttempts { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public string? VoidStatus { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();
}
