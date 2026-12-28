using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>Lifecycle of an order's payment. Stored as text.</summary>
public static class PaymentState
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Cancelled = "Cancelled";
}

/// <summary>
/// Payment state for an order (1:1 with Order). Holds the identifiers and the statuses PayPal reported for the
/// hold, the capture and the refunds. Never holds card details.
/// </summary>
public class Payment
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    /// <summary>Random per-payment reference used to build PayPal request ids (never reused across payments or databases).</summary>
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = PaymentState.AwaitingPayment;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;

    /// <summary>Bumped after a declined attempt so the next attempt gets a fresh PayPal order.</summary>
    public int Attempt { get; set; }
    public string? PayPalOrderId { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int Reauthorizations { get; set; }

    /// <summary>Safe description of the card used, e.g. "VISA ending 1111".</summary>
    public string? PaymentSource { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund
{
    public int Id { get; set; }
    public int PaymentId { get; set; }
    /// <summary>PayPal's refund id.</summary>
    public string RefundId { get; set; } = string.Empty;
    /// <summary>One-way token derived from the caller's idempotency key.</summary>
    public string KeyToken { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A vaulted card. Only PayPal's token and non-sensitive display data are kept.</summary>
public class SavedPaymentMethod
{
    public int Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string VaultId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public bool Deleted { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>The PayPal vault customer id standing for one user.</summary>
public class VaultCustomer
{
    public int Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string CustomerId { get; set; } = string.Empty;
}
