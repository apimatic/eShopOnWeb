using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public static class PaymentStatus
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string AuthorizationExpired = "AuthorizationExpired";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Cancelled = "Cancelled";
}

/// <summary>
/// Payment state of an <see cref="OrderAggregate.Order"/>. Holds the identifiers and statuses PayPal owns
/// (authorization, capture) so later requests can act on them. Never holds card data.
/// </summary>
public class OrderPayment : BaseEntity
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    /// <summary>Unique per payment; part of every PayPal request id so ids never collide across databases or deployments sharing a PayPal account.</summary>
    public string RequestNonce { get; set; } = Guid.NewGuid().ToString("N");
    public string Status { get; set; } = PaymentStatus.AwaitingPayment;
    public string CurrencyCode { get; set; } = string.Empty;
    public decimal ExpectedTotal { get; set; }
    /// <summary>Count of definitively failed authorization attempts; part of the PayPal idempotency key.</summary>
    public int FailedAttempts { get; set; }
    public string? FailureMessage { get; set; }

    public string? PaypalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public string? AuthorizationExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }
    public string? SavedPaymentMethodVaultId { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PaypalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public decimal RefundedAmount { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
