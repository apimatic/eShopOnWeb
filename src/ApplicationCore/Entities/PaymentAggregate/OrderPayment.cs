using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>Lifecycle of the money attached to an order.</summary>
public static class PaymentStatus
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string ChallengeRequired = "ChallengeRequired";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Voided = "Voided";
}

/// <summary>
/// The payment state PayPal owns for one eShop order (1:1 with Order). The order itself is reused unchanged;
/// "awaiting payment" is simply a payment row in <see cref="PaymentStatus.AwaitingPayment"/>.
/// Never holds card data: only brand / last digits of the card used.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = PaymentStatus.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>Incremented after a definitive PayPal refusal so the next attempt uses a fresh PayPal-Request-Id.</summary>
    public int Attempt { get; set; }

    /// <summary>
    /// Random per payment; every PayPal-Request-Id derives from it so ids stay unique across deployments that
    /// share one PayPal account (PayPal replays the stored answer for a repeated request id).
    /// </summary>
    public string RequestSalt { get; set; } = Guid.NewGuid().ToString("N");

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLastDigits { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<OrderRefund> Refunds { get; set; } = new();
}

public class OrderRefund : BaseEntity
{
    public int OrderPaymentId { get; set; }
    public int OrderId { get; set; }
    /// <summary>Caller-supplied idempotency key; unique per order.</summary>
    public string CallerKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    /// <summary>Pending (sent, outcome not yet known) / Completed / Failed / Cancelled / Unknown.</summary>
    public string Status { get; set; } = "Pending";
    public string? PayPalRefundId { get; set; }
    public decimal? PayPalFeeRefunded { get; set; }
    public decimal? NetRefunded { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
