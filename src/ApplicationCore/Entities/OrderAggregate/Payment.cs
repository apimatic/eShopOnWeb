using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The slice of PayPal state an order needs so any later request can act on it: ids and current
/// status for the hold (authorization), the capture and the refunds. Never holds card details.
/// </summary>
public class Payment : BaseEntity
{
    public int OrderId { get; set; }

    /// <summary>Incremented after a definitively failed attempt so a retry uses fresh PayPal request ids.</summary>
    public int Attempt { get; set; } = 1;

    /// <summary>Merchant-unique reference (eshop-{orderId}-{nonce}) used as invoice id and as the base of every PayPal-Request-Id,
    /// so ids never collide with other deployments sharing the same PayPal account.</summary>
    public string Reference { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    /// <summary>Safe card description (brand + last four digits) for display only.</summary>
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? PaymentMethodId { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();

    public decimal RefundedAmount => Refunds
        .Where(r => !PaymentRefund.IsNotCounted(r.Status))
        .Sum(r => r.Amount);
}

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }

    /// <summary>The caller-supplied idempotency key, unique per payment.</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = "REQUESTED";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public static bool IsNotCounted(string status) =>
        string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status, "CANCELLED", StringComparison.OrdinalIgnoreCase);
}
