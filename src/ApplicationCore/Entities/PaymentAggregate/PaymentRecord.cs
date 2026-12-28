using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public enum PaymentStatus
{
    AwaitingPayment = 0,
    Authorized = 1,
    Captured = 2,
    Cancelled = 3,
    PartiallyRefunded = 4,
    Refunded = 5,
    AuthorizationExpired = 6
}

/// <summary>
/// Payment state for one eShop order. Holds only identifiers and statuses owned by PayPal;
/// never card numbers, security codes or card expiry.
/// </summary>
public class PaymentRecord : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    /// <summary>Random, stable per-payment reference; PayPal requires invoice ids to be unique per transaction.</summary>
    public string InvoiceRef { get; set; } = "eshop-" + Guid.NewGuid().ToString("N")[..16];
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public PaymentStatus Status { get; set; } = PaymentStatus.AwaitingPayment;

    /// <summary>Incremented after a failed/voided authorization so a new PayPal request id is used.</summary>
    public int Attempt { get; set; } = 1;
    public int Renewals { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public decimal RefundedAmount { get; set; }

    /// <summary>Saved card used to pay (null for a one-off card).</summary>
    public Guid? PaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<RefundRecord> Refunds { get; set; } = new();
}

public class RefundRecord : BaseEntity
{
    public int PaymentRecordId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A card the shopper vaulted at PayPal. Only the PayPal token and display data are kept.</summary>
public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    public Guid PublicId { get; set; } = Guid.NewGuid();
    public string BuyerId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
