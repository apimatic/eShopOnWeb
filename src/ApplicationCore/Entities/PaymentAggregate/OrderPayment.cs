using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The PayPal-owned state of an order's payment: ids and last known statuses of the PayPal order,
/// the authorization (hold) and the capture. Never holds card numbers.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string Currency { get; set; } = string.Empty;
    /// <summary>Number of PayPal orders created for this eShop order (feeds the request id).</summary>
    public int Attempts { get; set; }
    public int? SavedPaymentMethodId { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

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

    public DateTimeOffset? VoidedAt { get; set; }
}
