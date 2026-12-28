using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The slice of PayPal-owned state an order needs to be acted on by a later request:
/// ids and current status of the PayPal order, the authorization (hold) and the capture.
/// Never holds card data.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }
    /// <summary>Incremented after each definitive authorization refusal so that a retry with another card gets fresh PayPal request ids.</summary>
    public int AuthorizeAttempts { get; set; }

    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public DateTimeOffset? VoidedAt { get; set; }
}
