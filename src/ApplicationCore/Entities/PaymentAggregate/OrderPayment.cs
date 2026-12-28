using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The state PayPal owns for one eShop order: the hold (authorization), the capture and the refunds.
/// Holds only provider identifiers and statuses - never card details.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    /// <summary>Random per-payment token that keeps PayPal request ids and invoice ids unique even if order ids are ever reused.</summary>
    public string Reference { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 12);
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Incremented after a recorded decline so a fresh PayPal request id is used for the retry.</summary>
    public int PayAttempt { get; set; } = 1;
    public int ReauthCount { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? PayPalOrderStatus { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public decimal RefundedAmount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    /// <summary>Caller supplied idempotency key (as sent).</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public string PayPalRefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A card vaulted at PayPal for a shopper. Only recognisable, non-sensitive attributes are kept.</summary>
public class SavedPaymentMethod
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string PayPalCustomerId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? NameOnCard { get; set; }
    /// <summary>Caller supplied Idempotency-Key for the save request, if any.</summary>
    public string? RequestKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
