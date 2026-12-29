using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Payment state of one eShop order (1:1 with <c>Order</c>). Holds the PayPal-owned ids and statuses
/// needed to act on the payment in a later request. Never holds card data. Money is in minor units.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = PaymentStatus.AwaitingPayment;

    public long AmountMinor { get; set; }
    public string Currency { get; set; } = string.Empty;

    /// <summary>Bumped after a definite decline so a retried payment gets fresh PayPal request ids.</summary>
    public int Attempt { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthCount { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public long? CapturedMinor { get; set; }
    public long? PayPalFeeMinor { get; set; }
    public long? NetMinor { get; set; }

    public string? LastErrorCode { get; set; }
    public string? LastErrorDebugId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Optimistic concurrency token, regenerated on every save.</summary>
    public Guid Version { get; set; } = Guid.NewGuid();

    /// <summary>Random per-payment tag. PayPal request ids and invoice ids are scoped to the PayPal app (shared by every
    /// deployment using the same credentials), so ours must be unique across databases.</summary>
    public string Nonce { get; set; } = Guid.NewGuid().ToString("N")[..12];

    public string InvoiceId => $"ESHOP-{Nonce}-{OrderId}-{Attempt}";
}

public class PaymentRefund : BaseEntity
{
    public int OrderId { get; set; }
    /// <summary>SHA-256 hex of the caller's idempotency key (scoped per order).</summary>
    public string KeyHash { get; set; } = string.Empty;
    public string CaptureId { get; set; } = string.Empty;
    public long AmountMinor { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string State { get; set; } = RefundState.Requested;
    public string? PayPalRefundId { get; set; }
    public string? PayPalStatus { get; set; }
    public string CustomId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A card vaulted at PayPal for one shopper. Only a PayPal token reference and display data are kept.</summary>
public class SavedPaymentMethod : BaseEntity
{
    /// <summary>Public id handed to the shopper (the PayPal token id never leaves the server).</summary>
    public Guid PublicId { get; set; } = Guid.NewGuid();
    public string BuyerId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string State { get; set; } = SavedCardState.Active;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
