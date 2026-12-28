using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public static class PaymentState
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Voided = "Voided";
    public const string PayerActionRequired = "PayerActionRequired";
}

/// <summary>PayPal-owned state of an order's payment (ids + statuses). Never holds card data.</summary>
public class PayPalPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string State { get; set; } = PaymentState.AwaitingPayment;
    public string Currency { get; set; } = "";
    public decimal Total { get; set; }
    public int Attempt { get; set; } = 1;
    public int ReauthCount { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PayPalOrderStatus { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string? AuthorizationCreated { get; set; }
    public string? AuthorizationExpires { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }

    public DateTimeOffset? CapturedAt { get; set; }
    public string? LastError { get; set; }
    public byte[]? RowVersion { get; set; }

    public List<PayPalRefund> Refunds { get; set; } = new();
}

public class PayPalRefund : BaseEntity
{
    public int PayPalPaymentId { get; set; }
    public int OrderId { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public decimal Amount { get; set; }
    public string? PayPalRefundId { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A vaulted card: PayPal vault id + a safe description only.</summary>
public class SavedPaymentMethod : BaseEntity
{
    public string ShopperId { get; set; } = "";
    public string VaultId { get; set; } = "";
    public string Brand { get; set; } = "";
    public string Last4 { get; set; } = "";
    public string? Expiry { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
