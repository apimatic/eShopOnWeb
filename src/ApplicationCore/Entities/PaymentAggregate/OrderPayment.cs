using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Payment state of an eShop order. Holds only PayPal-owned identifiers and statuses, never card data.
/// Keyed by the order id (one payment per order).
/// </summary>
public class OrderPayment
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = PaymentStatus.AwaitingPayment;

    /// <summary>Makes PayPal request ids unique to this payment row (a rebuilt store must not replay old PayPal results).</summary>
    public string Nonce { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;

    /// <summary>Counts authorize attempts, so each attempt uses its own PayPal request id.</summary>
    public int AuthorizeAttempts { get; set; }
    /// <summary>Counts settle (capture/void) attempts, so each attempt uses its own PayPal request id.</summary>
    public int SettleAttempts { get; set; }

    public string? PaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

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

    public string? LastError { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A claim that makes a payment action single-shot per order. Primary key is (OrderId, Kind).</summary>
public class PaymentClaim
{
    public int OrderId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public const string Authorize = "authorize";
    public const string Settle = "settle";
}

/// <summary>One refund. Primary key is (OrderId, KeyHash): the same idempotency key never refunds twice.</summary>
public class RefundRecord
{
    public int OrderId { get; set; }
    public string KeyHash { get; set; } = string.Empty;
    public int Slot { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    /// <summary>Initiated until PayPal answers; then PayPal's own status.</summary>
    public string Status { get; set; } = Initiated;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public const string Initiated = "INITIATED";
}

/// <summary>Serialises refunds of one order: primary key (OrderId, Slot), slot = refund count + 1.</summary>
public class RefundSlot
{
    public int OrderId { get; set; }
    public int Slot { get; set; }
}

/// <summary>A card the shopper vaulted at PayPal. Only the PayPal vault id and a safe description are kept.</summary>
public class SavedPaymentMethod
{
    public string Id { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Dedupes saving a card when the caller supplies an idempotency key. PK (UserName, IdempotencyKey).</summary>
public class PaymentMethodClaim
{
    public string UserName { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? PaymentMethodId { get; set; }
}
