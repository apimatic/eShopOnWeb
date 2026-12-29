using System;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public static class PaymentStatus
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Fulfilled = "Fulfilled"; // captured
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Cancelled = "Cancelled"; // hold released (or never paid)
}

/// <summary>
/// Payment/fulfilment state of an <see cref="Order"/> plus the PayPal-owned state (ids and statuses)
/// needed to act on it in a later request. Never holds card data.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public Order Order { get; set; } = null!;

    public string Status { get; set; } = PaymentStatus.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Bumped after a definite pay failure so a retry with new card details is a new PayPal request.</summary>
    public int PayAttempt { get; set; }
    public string? PaymentMethodId { get; set; }

    /// <summary>The invoice_id PayPal holds for this attempt (unique per attempt: PayPal refuses duplicate invoice ids).</summary>
    public string? InvoiceId { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public string? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public string? VoidStatus { get; set; }
}

public class RefundRecord : BaseEntity
{
    public int OrderId { get; set; }
    /// <summary>SHA-256 of the caller's idempotency key.</summary>
    public string KeyHash { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class SavedPaymentMethod : IAggregateRoot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
