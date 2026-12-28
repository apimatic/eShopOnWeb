using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The payment-processor state for one order: the hold (authorization), the capture and the refunds.
/// Holds identifiers, statuses and amounts only — never card details.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Counts authorization attempts, so a retry after a decline uses a fresh processor order.</summary>
    public int AttemptNumber { get; set; }

    /// <summary>Random per-attempt token folded into invoice ids and request keys.</summary>
    public string Nonce { get; set; } = string.Empty;
    public string? ProcessorOrderId { get; set; }

    // The card the hold was placed on (safe description only).
    public string? SavedCardId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

    // The hold.
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }

    // The capture.
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? ProcessorFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();

    public decimal RefundedAmount() =>
        Refunds.Where(r => !string.Equals(r.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
                           && !string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
               .Sum(r => r.Amount);

    public decimal RefundableAmount() => Math.Max(0m, (CapturedAmount ?? 0m) - RefundedAmount());
}
