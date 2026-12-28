using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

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
/// Payment/fulfilment state of an Order, plus the PayPal-owned ids and statuses needed to act on it later.
/// Never holds card numbers, CVV or full expiry.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string State { get; set; } = PaymentStates.AwaitingPayment;
    public string Currency { get; set; } = string.Empty;
    public decimal OrderTotal { get; set; }

    public string? PayPalOrderId { get; set; }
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

    public int FailedAuthorizations { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class OrderRefund : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string CallerKey { get; set; } = string.Empty;
    public string PayPalRefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class SavedPaymentMethod : BaseEntity, IAggregateRoot
{
    public string ShopperId { get; set; } = string.Empty;
    public string PayPalTokenId { get; set; } = string.Empty;
    public string PayPalCustomerId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? SaveKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
