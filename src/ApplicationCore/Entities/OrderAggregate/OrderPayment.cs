using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The payment-processor state for one order: the PayPal ids and last-known statuses of the hold,
/// the capture and (via <see cref="Refunds"/>) the refunds. Never holds card details; only the masked
/// description PayPal returns (brand / last digits).
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }

    /// <summary>Incremented when a declined/abandoned PayPal order is replaced by a new attempt.</summary>
    public int Attempt { get; set; } = 1;

    /// <summary>Random per-payment value woven into every PayPal request id so ids never collide across databases/deployments sharing a PayPal account.</summary>
    public string RequestSalt { get; set; } = Guid.NewGuid().ToString("N");

    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int Reauthorizations { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

    public List<OrderRefund> Refunds { get; set; } = new();
}

public class OrderRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    public int OrderId { get; set; }
    /// <summary>The caller-supplied idempotency key.</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public string PayPalRefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Maps a shopper to the PayPal vault customer holding their saved cards (a handle, not card data).</summary>
public class PaymentCustomer
{
    public string BuyerId { get; set; } = string.Empty;
    public string PayPalCustomerId { get; set; } = string.Empty;
}

/// <summary>
/// A card a shopper saved: PayPal's vault token id plus the masked description PayPal returned (brand, last digits,
/// expiry, cardholder name). Ownership of a saved card is decided by this row, never by a client-supplied id.
/// </summary>
public class SavedPaymentMethod : BaseEntity
{
    public string BuyerId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
