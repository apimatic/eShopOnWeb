using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The payment of one eShop order and the state PayPal owns for it (ids + statuses of the
/// hold, the capture and the refunds). Never holds card data beyond brand / last four digits.
/// </summary>
public class Payment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }

    /// <summary>Stable random reference used to build PayPal request ids (unique across databases).</summary>
    public Guid Reference { get; set; } = Guid.NewGuid();

    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Pending, Authorized, Captured, Voided or Declined.</summary>
    public string Status { get; set; } = PaymentStatus.Pending;

    /// <summary>Incremented after a recorded decline so a deliberate retry gets fresh PayPal request ids.</summary>
    public int AuthAttempt { get; set; } = 1;
    /// <summary>Incremented whenever the authorization is renewed or replaced.</summary>
    public int AuthGeneration { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public string? VoidStatus { get; set; }

    /// <summary>Vault id when paid with a saved card (a PayPal token, not card data).</summary>
    public string? SavedVaultId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public static class PaymentStatus
{
    public const string Pending = "Pending";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string Voided = "Voided";
    public const string Declined = "Declined";
}

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    /// <summary>Caller-supplied idempotency key (unique per payment).</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public int Attempt { get; set; } = 1;
    public string? RefundId { get; set; }
    /// <summary>Requested, Pending, Completed, Failed, Cancelled (PayPal's words once known).</summary>
    public string Status { get; set; } = "Requested";
    public decimal Amount { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
