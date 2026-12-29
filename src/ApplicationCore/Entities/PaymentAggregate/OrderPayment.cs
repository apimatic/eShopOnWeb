using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public static class PaymentStatus
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string Voided = "Voided";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string PaymentFailed = "PaymentFailed";
}

/// <summary>
/// Payment / fulfilment state of an eShop Order and the PayPal-owned state needed to act on it later.
/// Never holds card details.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = PaymentStatus.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public int Attempt { get; set; } = 1;
    /// <summary>Random, per-order component of PayPal request ids so ids are unique across databases/environments.</summary>
    public string PaymentKey { get; set; } = Guid.NewGuid().ToString("N");
    public string? FailureReason { get; set; }
    public Guid? SavedPaymentMethodId { get; set; }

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
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<OrderRefund> Refunds { get; set; } = new();
}

public class OrderRefund : BaseEntity
{
    public int OrderId { get; set; }
    public int OrderPaymentId { get; set; }
    public string CallerKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string? PayPalRefundId { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A vaulted card. Only the PayPal token reference and a safe description are kept.</summary>
public class SavedPaymentMethod
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string OwnerId { get; set; } = string.Empty;
    public string PayPalPaymentTokenId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
