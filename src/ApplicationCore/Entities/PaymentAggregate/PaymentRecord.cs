using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The payment state for one eShop order: the identifiers and statuses PayPal owns for the
/// hold (authorization), the capture and the refunds. Never holds card details.
/// </summary>
public class PaymentRecord : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Incremented after a definite decline so a retry with another card uses a fresh PayPal request id.</summary>
    public int Attempt { get; set; }
    /// <summary>The invoice id sent to PayPal (PayPal requires it unique per merchant account); starts with ESHOP-{orderId}-.</summary>
    public string InvoiceId { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }

    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

    public List<RefundRecord> Refunds { get; set; } = new();
}
