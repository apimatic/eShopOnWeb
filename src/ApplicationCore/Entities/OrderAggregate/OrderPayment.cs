using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The state PayPal owns for one order's payment: the hold (authorization), the capture and
/// the refund total. Card details are never stored — only brand and last four digits.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Random per-payment token that leads every PayPal request id, so ids never collide across orders or database resets.</summary>
    public string Reference { get; set; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>Incremented only after a definitive refusal, so a retry of an unknown outcome reuses the same PayPal request id.</summary>
    public int AttemptNo { get; set; } = 1;

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public bool Reauthorized { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public decimal RefundedAmount { get; set; }
    public string? VoidStatus { get; set; }

    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

    public List<OrderRefund> Refunds { get; set; } = new();
}

public class OrderRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    public int OrderId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
