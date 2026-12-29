using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The PayPal-side state of one eShop order: ids and statuses of the hold (authorization),
/// the capture and its fee/net. Never holds card details.
/// </summary>
public class Payment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Increments after a terminally failed (declined) attempt so a retry with another card is a new intent.</summary>
    public int Attempt { get; set; } = 1;
    public string InvoiceId { get; set; } = string.Empty;

    /// <summary>Random per-attempt token mixed into the invoice id and PayPal request ids, so they stay unique per merchant account even if order ids repeat (fresh/in-memory databases).</summary>
    public string Salt { get; set; } = string.Empty;
    public string? SavedPaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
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
    public string? LastError { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();
}
