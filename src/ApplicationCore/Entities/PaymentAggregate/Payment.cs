using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The local mirror of the state PayPal owns for one order's payment: the hold (authorization),
/// the capture and the refunds. Never holds card data.
/// </summary>
public class Payment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Incremented after a recorded decline so a new attempt gets fresh PayPal request ids.</summary>
    public int Attempts { get; set; }

    /// <summary>Unique, non-secret reference for this payment; seeds PayPal request ids, invoice ids and custom ids.</summary>
    public string Reference { get; set; } = string.Empty;

    public string? PayPalOrderId { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    /// <summary>True when PayPal had not yet reported fee/net on the capture.</summary>
    public bool FeePending { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string RefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A card vaulted at PayPal for a shopper. Only the token and a safe description are kept.</summary>
public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    public string OwnerId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    /// <summary>Hash of the caller-supplied save request id, so a repeated save finds this card instead of vaulting again.</summary>
    public string? RequestKey { get; set; }
}
