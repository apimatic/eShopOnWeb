using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The payment of one order: the state PayPal owns (ids and statuses of the hold, the capture and the refunds),
/// so a later request can act on it. Never holds card data.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string State { get; set; } = PaymentStates.None;
    /// <summary>Unique reference sent to PayPal as the purchase unit custom id; links PayPal transactions back to this order.</summary>
    public string Reference { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = string.Empty;
    /// <summary>The order total the hold was placed for.</summary>
    public decimal Amount { get; set; }

    /// <summary>Incremented when a refused authorization attempt is released, so each attempt has its own PayPal request id.</summary>
    public int AuthorizeAttempt { get; set; } = 1;
    public string? SavedPaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    /// <summary>PayPal's hard expiry of the authorization (expiration_time).</summary>
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? LastReauthorizedAt { get; set; }
    public int ReauthorizeCount { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string? PayPalRefundId { get; set; }
    /// <summary>PayPal's status, or <c>Reserved</c> (about to be sent) / <c>Unknown</c> (outcome not yet settled).</summary>
    public string Status { get; set; } = "Reserved";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Reserved, unknown and live PayPal refunds all count against what was captured.</summary>
    public bool CountsAgainstCapture => Status != "FAILED" && Status != "CANCELLED";
}
