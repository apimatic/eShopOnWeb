using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The payment-processor state of one order: the ids and last known statuses of the hold
/// (authorization) and the capture, so a later request can act on them. Refunds are in <see cref="OrderRefund"/>.
/// Never holds card details.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    /// <summary>Globally unique reference sent to PayPal as custom_id and used to derive every PayPal request id (the PayPal account may be shared with other deployments).</summary>
    public string Reference { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Order total the hold was requested for.</summary>
    public decimal Amount { get; set; }
    /// <summary>Bumped only after a definitive decline, so a retry after a decline is a new attempt but a retry after an unknown outcome is not.</summary>
    public int Attempt { get; set; } = 1;
    public int Reauthorizations { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    /// <summary>Safe description (brand + last digits) of what paid, when it was a saved card.</summary>
    public string? PaidWith { get; set; }
}
