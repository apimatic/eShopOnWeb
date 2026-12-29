using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// Payment state for one order. Holds PayPal-owned identifiers and statuses (never card data).
/// </summary>
public class Payment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }

    /// <summary>Random, unique per payment: namespaces PayPal request ids and invoice ids so two deployments sharing one PayPal account never collide.</summary>
    public string Reference { get; set; } = Guid.NewGuid().ToString("N")[..16];

    public string OwnerId { get; set; } = string.Empty;
    public PaymentStatus Status { get; set; } = PaymentStatus.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal OrderTotal { get; set; }

    /// <summary>Incremented after a definitive payment failure so a retry uses fresh PayPal request ids.</summary>
    public int Attempt { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public string? PaymentMethodId { get; set; }
    public string? FailureReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<PaymentRefund> Refunds { get; set; } = new();
}
