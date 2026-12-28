using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The payment for one eShop order. Holds the state PayPal owns (ids + current status of the
/// authorization, the capture and the refunds). Never holds card details.
/// </summary>
public class Payment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Number of declined authorization attempts; part of the PayPal idempotency key.</summary>
    public int AttemptCount { get; set; }
    public string? PayPalOrderId { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public string? PaymentMethodBrand { get; set; }
    public string? PaymentMethodLastDigits { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    /// <summary>Caller-supplied idempotency key (scoped to the payment).</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
