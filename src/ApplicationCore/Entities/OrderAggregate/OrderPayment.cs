using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The slice of PayPal state an order needs later: ids and current statuses of the PayPal order,
/// the authorization (hold), the capture and the money figures PayPal reported.
/// Never holds card details - only a safe description of the card used.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }

    /// <summary>Random per-payment token that namespaces every PayPal-Request-Id we send (ids stay unique across DB resets / shared accounts).</summary>
    public string RequestToken { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 12);
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Incremented each time a fresh PayPal order is needed (after a definite decline / expiry).</summary>
    public int Attempt { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }

    public string? VoidStatus { get; set; }

    /// <summary>Saved card used to pay (PayPal vault token id), if any.</summary>
    public string? PaymentMethodId { get; set; }
    /// <summary>e.g. "Visa ending 1111" - safe to show.</summary>
    public string? CardDescription { get; set; }
}
