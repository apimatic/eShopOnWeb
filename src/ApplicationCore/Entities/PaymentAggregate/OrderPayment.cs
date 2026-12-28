using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Payment state for one order (1:1 with Order). Holds only identifiers and statuses PayPal owns;
/// never card details.
/// </summary>
public class OrderPayment
{
    public int Id { get; set; }
    public int OrderId { get; set; }

    /// <summary>Our reference sent to PayPal as invoice id; unique per order even across database resets.</summary>
    public string InvoiceId { get; set; } = string.Empty;

    public string State { get; set; } = PaymentState.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal OrderTotal { get; set; }

    /// <summary>Incremented after every definite refusal so a retried pay is a new PayPal request.</summary>
    public int PayAttempt { get; set; }
    public Guid? SavedPaymentMethodId { get; set; }

    public string? PayPalOrderId { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    /// <summary>How many times the hold has been re-created (reauthorize/new authorization); part of PayPal request ids.</summary>
    public int AuthorizationGeneration { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
