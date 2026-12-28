using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Mirror of the state PayPal owns for one order: the hold (authorization), the capture and the refunds.
/// Never holds card details.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    /// <summary>Opaque per-payment reference: seeds every PayPal request id / invoice id so a re-created database cannot collide with an earlier one on the same PayPal account.</summary>
    public string Reference { get; set; } = Guid.NewGuid().ToString("N")[..16];
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PaymentMethodId { get; set; }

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

    public DateTimeOffset? VoidedAt { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    /// <summary>The caller-supplied idempotency key (scoped by order).</summary>
    public string CallerKey { get; set; } = string.Empty;
    public string? RefundId { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
