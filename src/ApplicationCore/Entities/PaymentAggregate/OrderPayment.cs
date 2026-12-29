using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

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
/// Payment and fulfilment state of one Order. Holds only PayPal identifiers and statuses -
/// never card details.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string State { get; set; } = PaymentState.AwaitingPayment;
    /// <summary>Reference sent to PayPal as invoice_id/custom_id; unique per payment.</summary>
    public string InvoiceRef { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string? PaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    /// <summary>Incremented after a definitive card rejection so the next try uses a fresh PayPal request id.</summary>
    public int PayAttempt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class PaymentRefund : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    /// <summary>Caller-supplied idempotency key, unique per order.</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string? PayPalRefundId { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    /// <summary>The PayPal vault id; this is the public paymentMethodId.</summary>
    public string VaultId { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAt { get; set; }
}
