using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public static class PaymentStates
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string PaymentFailed = "PaymentFailed";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string Cancelled = "Cancelled";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
}

/// <summary>
/// Payment and fulfilment state for one eShop order, plus the PayPal-owned ids/statuses needed to act on it later.
/// Never holds card details.
/// </summary>
public class PaymentRecord : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Order? Order { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string State { get; set; } = PaymentStates.AwaitingPayment;
    public int Attempt { get; set; } = 1;
    /// <summary>Random per record; part of every PayPal request id / invoice id so ids can never collide across database resets.</summary>
    public string KeyNonce { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string? LastError { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int PaymentRecordId { get; set; }
    public int OrderId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string RefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A card vaulted at PayPal. Only masked descriptors are kept; <see cref="PayPalTokenId"/> is the public paymentMethodId.</summary>
public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    public string BuyerId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Maps a shopper to their PayPal vault customer. DeletionEpoch feeds the save-card idempotency key.</summary>
public class ShopperVaultCustomer : BaseEntity, IAggregateRoot
{
    public string BuyerId { get; set; } = string.Empty;
    public string MerchantCustomerId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public int DeletionEpoch { get; set; }
    public string KeyNonce { get; set; } = Guid.NewGuid().ToString("N")[..12];
}
