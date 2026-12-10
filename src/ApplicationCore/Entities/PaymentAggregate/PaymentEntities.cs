using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The PayPal-side state of one eShop order: ids and last known statuses of the hold, the capture and its
/// money breakdown. Never holds card details.
/// </summary>
public class OrderPayment
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Authorizing | Authorized | AuthorizationUnknown | Captured | CapturePending | Voided</summary>
    public string State { get; set; } = "Authorizing";

    /// <summary>Per-attempt nonce used in PayPal request ids: a retry after a refusal must not replay a cached refusal.</summary>
    public string AttemptId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>invoice_id sent to PayPal (unique per attempt); reconciliation matches on it.</summary>
    public string? InvoiceId { get; set; }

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

    // Display-safe description of what paid
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? PaymentMethodId { get; set; }
}

/// <summary>Claim row: its primary key refuses a second caller of the same operation.</summary>
public class PaymentClaim
{
    public string Key { get; set; } = string.Empty; // e.g. "order:12:AUTHORIZE"
    public string State { get; set; } = "InProgress";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A refund and, by its primary key (OrderId, CallerKey), the claim on the caller's idempotency key.</summary>
public class PaymentRefund
{
    public int OrderId { get; set; }
    public string CallerKey { get; set; } = string.Empty;
    public string RefundRef { get; set; } = string.Empty; // local reference, also sent as custom_id
    public decimal Amount { get; set; }
    public string? PayPalRefundId { get; set; }
    public string Status { get; set; } = "Pending";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Reserves a slice of the captured amount; PK (OrderId, Sequence) serialises concurrent refunds.</summary>
public class RefundSlot
{
    public int OrderId { get; set; }
    public int Sequence { get; set; }
    public string CallerKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
}

/// <summary>A vaulted card. Only PayPal's token id and display-safe attributes are stored.</summary>
public class SavedCard
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Owner { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Claim on a saved-card creation request, PK (Owner, ClientRequestId).</summary>
public class SavedCardClaim
{
    public string Owner { get; set; } = string.Empty;
    public string ClientRequestId { get; set; } = string.Empty;
    public string PaymentMethodId { get; set; } = string.Empty;
    public bool Completed { get; set; }
}
