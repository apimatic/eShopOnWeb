using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public static class PaymentStatus
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorizing = "Authorizing";
    public const string Authorized = "Authorized";
    public const string AuthorizationFailed = "AuthorizationFailed";
    public const string Capturing = "Capturing";
    public const string Captured = "Captured";
    public const string Voiding = "Voiding";
    public const string Voided = "Voided";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
}

/// <summary>
/// Payment and fulfilment state of one eShop order, plus the identifiers PayPal owns
/// (order, authorization, capture) so later requests can act on them.
/// Never holds card numbers, CVV or full expiry/PAN data.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = PaymentStatus.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Changes for every new payment attempt; derives PayPal idempotency keys.</summary>
    public string AttemptId { get; set; } = Guid.NewGuid().ToString("N");

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    /// <summary>Safe card description (brand + last digits) for display only.</summary>
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }
    public string? SavedPaymentMethodId { get; set; }

    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    public int OrderId { get; set; }
    /// <summary>Caller-supplied idempotency key, unique per order.</summary>
    public string CallerKey { get; set; } = string.Empty;
    public string PayPalRequestId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string? PayPalRefundId { get; set; }
    /// <summary>Pending (outcome not yet known), Completed, Failed, Cancelled, PayPal Pending.</summary>
    public string Status { get; set; } = "Requested";
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A card a shopper vaulted at PayPal. Only the PayPal vault id and display data are kept.</summary>
public class SavedPaymentMethod
{
    /// <summary>PayPal vault payment-token id (the paymentMethodId).</summary>
    public string Id { get; set; } = string.Empty;
    public string BuyerId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public bool Deleted { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
