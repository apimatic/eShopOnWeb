using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Payment and fulfilment state of one <c>Order</c> (1:1). Holds the PayPal ids/statuses a later request
/// needs to act on the payment. Never holds card numbers, expiry dates of full cards beyond month/year, or CVV.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public PaymentState State { get; set; } = PaymentState.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Count of definitively rejected pay attempts; part of the PayPal request id so a retry after a decline is a new intent while a double click is not.</summary>
    public int RejectedPayAttempts { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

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

    public decimal RefundedTotal { get; set; }

    // Safe, display-only description of the card used.
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? CardExpiry { get; set; }
    public Guid? SavedPaymentMethodId { get; set; }
}
