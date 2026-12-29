using System;
using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public static class PaymentStates
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string Voided = "Voided";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Failed = "Failed";
    public const string AuthorizationUnrenewable = "AuthorizationUnrenewable";
}

/// <summary>Payment/fulfilment state of one order plus the PayPal-owned ids and statuses needed by later requests. Holds no card data.</summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string State { get; set; } = PaymentStates.AwaitingPayment;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public bool Fulfilled { get; set; }
    public string InvoiceBase { get; set; } = string.Empty;
    public string? FailureReason { get; set; }

    public int AuthAttempt { get; set; }
    public int ReauthCount { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public decimal RefundedTotal { get; set; }
}

public class PaymentRefund : BaseEntity
{
    public int OrderId { get; set; }
    public string KeyHash { get; set; } = string.Empty;
    public string PayPalRequestId { get; set; } = string.Empty;
    public string RefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A vaulted card: only PayPal's token id and descriptive, non-sensitive metadata.</summary>
public class SavedPaymentMethod : BaseEntity
{
    public string BuyerId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class ShopperVaultProfile : BaseEntity
{
    public string BuyerId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public int Generation { get; set; }
    public string KeySalt { get; set; } = Guid.NewGuid().ToString("N");
}
