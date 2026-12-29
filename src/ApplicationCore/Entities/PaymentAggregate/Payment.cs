using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The payment state PayPal owns for one eShop order: ids and current status of the hold
/// (authorization), the capture and the refunds. Never contains card details.
/// </summary>
public class Payment : BaseEntity
{
    public int OrderId { get; set; }

    /// <summary>Random per-payment key used inside PayPal request ids, so ids stay unique even if local ids restart (DB reset).</summary>
    public string RequestKey { get; set; } = System.Guid.NewGuid().ToString("N");
    public string Currency { get; set; } = string.Empty;

    /// <summary>Order total this payment was created for.</summary>
    public decimal Amount { get; set; }

    /// <summary>Incremented only after PayPal definitively declines, so a retry gets fresh PayPal request ids.</summary>
    public int Attempt { get; set; } = 1;

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    /// <summary>Safe description of the paying card, e.g. VISA ending 1111.</summary>
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? SavedPaymentMethodId { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}
