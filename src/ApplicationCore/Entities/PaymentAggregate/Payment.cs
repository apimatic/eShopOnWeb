using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The PayPal-owned state of one order's payment: ids and last-known statuses of the order, authorization,
/// capture and refunds. Never holds card details.
/// </summary>
public class Payment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal ExpectedAmount { get; set; }

    /// <summary>Random, stable per payment; scopes every PayPal request id so keys never collide across orders or databases.</summary>
    public string Reference { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Increments after a definitive decline so a retry with another card is a new PayPal intent.</summary>
    public int AuthAttempt { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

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

    /// <summary>Safe description of the funding card (brand/last digits) as PayPal reports it.</summary>
    public string? CardDescription { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    public string CallerKey { get; set; } = string.Empty;
    public string PayPalRefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A vaulted card reference. Only PayPal's token id and a safe description are kept.</summary>
public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    public string OwnerId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string CustomerId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
