using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public static class OrderPaymentStatus
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string AuthorizationExpired = "AuthorizationExpired";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Cancelled = "Cancelled";
}

/// <summary>Payment and fulfilment state of an Order, including the state PayPal owns (ids and statuses).</summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
        /// <summary>Random, unique per payment: namespaces every PayPal request id and invoice id so they cannot collide across databases sharing one PayPal account.</summary>
    public string Ref { get; set; } = Guid.NewGuid().ToString("N");
    public string Status { get; set; } = OrderPaymentStatus.AwaitingPayment;
    public string Currency { get; set; } = "";
    public decimal Amount { get; set; }

    public string? PaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

    public string? PayPalOrderId { get; set; }
    public int AuthAttempts { get; set; }
    public int Reauthorizations { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }

    public DateTimeOffset? CancelledAt { get; set; }
}

public class PaymentRefund : BaseEntity
{
    public int OrderId { get; set; }
    /// <summary>The caller's idempotency key scoped to the order; unique.</summary>
    public string ScopedKey { get; set; } = "";
    public string CallerKey { get; set; } = "";
    public string PayPalRefundId { get; set; } = "";
    public string Status { get; set; } = "";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A card saved in the PayPal vault. Only the vault token and safe display metadata are kept.</summary>
public class SavedPaymentMethod : BaseEntity
{
    public string PaymentMethodId { get; set; } = Guid.NewGuid().ToString("N");
    public string OwnerUserName { get; set; } = "";
    public string VaultTokenId { get; set; } = "";
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
