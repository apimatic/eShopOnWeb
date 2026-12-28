using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public static class PaymentStates
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Voided = "Voided";
}

/// <summary>
/// Payment state of one Order (1:1). Holds only identifiers/status that PayPal owns and amounts;
/// never any card data.
/// </summary>
public class Payment
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string State { get; set; } = PaymentStates.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }

    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationCreatedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
    /// <summary>Bumped after a definitively refused authorize so a retry gets a fresh PayPal request id.</summary>
    public int AuthAttempt { get; set; }
    /// <summary>Random per-payment token that makes every merchant reference/request id sent to PayPal unique, even if order ids are ever reused.</summary>
    public string Reference { get; set; } = Guid.NewGuid().ToString("N")[..12];

    public string? PaymentMethodId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class PaymentRefund
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public string CallerKey { get; set; } = string.Empty;
    public string? PayPalRefundId { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A card vaulted at PayPal. Only the PayPal vault token and a safe description are kept.</summary>
public class PaymentMethod
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string BuyerId { get; set; } = string.Empty;
    public string VaultTokenId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public bool Deleted { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
