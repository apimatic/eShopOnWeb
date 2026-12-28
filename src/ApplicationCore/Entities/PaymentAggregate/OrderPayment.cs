using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The PayPal-side state of one eShop order: ids and status of the hold (authorization), the capture and the
/// refunds. Never holds card numbers, expiry or CVV.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal Amount { get; set; }

    /// <summary>AwaitingPayment, Authorized, Failed, Voided, Captured, PartiallyRefunded, Refunded.</summary>
    public string Status { get; set; } = PaymentStatuses.AwaitingPayment;

    /// <summary>Incremented only after a definite decline; part of the PayPal request id of the create call.</summary>
    public int AttemptNo { get; set; } = 1;
    public string? FailureReason { get; set; }

    public string? PayPalOrderId { get; set; }
    public string? PaymentMethodId { get; set; }   // saved card used, if any
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }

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

    public string? VoidStatus { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }

    public List<PaymentRefund> Refunds { get; set; } = new();
}

public static class PaymentStatuses
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Failed = "Failed";
    public const string Voided = "Voided";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
}
