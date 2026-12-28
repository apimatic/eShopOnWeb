using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Payment state of one Order (1:1). Holds only identifiers/status PayPal owns — never card details.
/// </summary>
public class Payment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public PaymentStatus Status { get; set; } = PaymentStatus.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    /// <summary>Number of earlier failed authorize attempts (part of the PayPal request id).</summary>
    public int Attempt { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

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
    public List<PaymentRefund> Refunds { get; set; } = new();
}

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    public string PaymentMethodId { get; set; } = Guid.NewGuid().ToString("N");
    public string OwnerId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string Last4 { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public bool Deleted { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
