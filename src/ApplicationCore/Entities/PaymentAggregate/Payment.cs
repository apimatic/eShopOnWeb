using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The payment state PayPal owns for one eShop order: the hold (authorization),
/// the capture and the refunds. Never holds card details.
/// </summary>
public class Payment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    /// <summary>Incremented after each failed payment attempt; part of the PayPal request ids.</summary>
    public int Attempt { get; set; }
    /// <summary>Random per payment row; keeps PayPal request ids unique across databases and restores.</summary>
    public string Nonce { get; set; } = Guid.NewGuid().ToString("N");
    public string Status { get; set; } = PaymentStatus.Pending;
    public string? FailureReason { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? PreviousAuthorizationIds { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }

    public string? SavedCardBrand { get; set; }
    public string? SavedCardLastDigits { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<PaymentRefund> Refunds { get; set; } = new();
}

public static class PaymentStatus
{
    public const string Pending = "PENDING";
    public const string Authorized = "AUTHORIZED";
    public const string Captured = "CAPTURED";
    public const string Voided = "VOIDED";
    public const string Failed = "FAILED";
}
