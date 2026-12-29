using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The PayPal-owned state of one order's payment: the hold (authorization), the capture and the
/// amounts PayPal reported. Never holds card details - only PayPal identifiers and amounts.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string Currency { get; set; } = string.Empty;
    /// <summary>The order total this payment was opened for.</summary>
    public decimal Amount { get; set; }

    /// <summary>1-based counter; bumped when PayPal declined the previous attempt so a retry can use another card.</summary>
    public int Attempt { get; set; } = 1;
    public string? PayPalOrderId { get; set; }
    /// <summary>Opaque id of the saved card used (if any); display only, not a foreign key.</summary>
    public string? PaymentMethodId { get; set; }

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
}
