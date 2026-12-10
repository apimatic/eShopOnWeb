using System;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>Lifecycle of the money attached to an order.</summary>
public static class PaymentStates
{
    public const string AwaitingPayment = "AwaitingPayment";
    public const string Authorized = "Authorized";
    public const string Captured = "Captured";
    public const string PartiallyRefunded = "PartiallyRefunded";
    public const string Refunded = "Refunded";
    public const string Cancelled = "Cancelled";
    /// <summary>The authorization went stale and could not be renewed; an operator has to act.</summary>
    public const string NeedsOperator = "NeedsOperator";
}

/// <summary>
/// Payment state for one <see cref="Order"/>, including the state PayPal owns (ids and statuses of the
/// authorization, capture and refunds) so that a later request can act on it. Never holds card data
/// beyond brand and last four digits.
/// </summary>
public class OrderPayment
{
    public int OrderId { get; set; }
    public Order? Order { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string State { get; set; } = PaymentStates.AwaitingPayment;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    /// <summary>Increments after each definitively rejected pay attempt so retries use fresh PayPal request ids.</summary>
    public int AuthAttempt { get; set; }

    /// <summary>Random per-order value mixed into every PayPal request id, so ids can never collide with another order that reuses this order number (e.g. after an in-memory database reset).</summary>
    /// <summary>Bumped when PayPal answers a capture/void/reauthorize with a 5xx, so the retry is not answered from PayPal's idempotency cache.</summary>
    public int KeyEpoch { get; set; }

    public string RequestNonce { get; set; } = Guid.NewGuid().ToString("N")[..12];

    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public int ReauthCount { get; set; }

    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }

    public string? VoidStatus { get; set; }
    public decimal RefundedAmount { get; set; }

    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? OperatorNote { get; set; }
}

/// <summary>Primary-key claim taken before a PayPal write so a second caller is refused by the store.</summary>
public class PaymentClaim
{
    public const string Authorize = "Authorize";
    public const string Settle = "Settle";

    public int OrderId { get; set; }
    public string Phase { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
    /// <summary>Pending, Unknown (outcome not settled) or Done.</summary>
    public string Outcome { get; set; } = "Pending";
    public string? PayPalRequestId { get; set; }
}

public class RefundRecord
{
    public int OrderId { get; set; }
    public string KeyHash { get; set; } = string.Empty;
    public int Seq { get; set; }
    public decimal Amount { get; set; }
    public string? RefundId { get; set; }
    /// <summary>Pending (not yet sent / unknown), or PayPal's refund status.</summary>
    public string Status { get; set; } = "Pending";
    public string PayPalRequestId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Claim on a position in an order's refund ledger so concurrent distinct refunds cannot overshoot the capture.</summary>
public class RefundSequence
{
    public int OrderId { get; set; }
    public int Seq { get; set; }
}

public class UserPaymentProfile
{
    public string BuyerId { get; set; } = string.Empty;
    public string MerchantCustomerId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    /// <summary>Bumped when PayPal answers a card save with a 5xx, so the retry uses a fresh PayPal request id.</summary>
    public int SaveAttempt { get; set; }
    /// <summary>Random value mixed into PayPal request ids for this shopper's card saves (see OrderPayment.RequestNonce).</summary>
    public string RequestNonce { get; set; } = Guid.NewGuid().ToString("N")[..12];
}

public class SavedPaymentMethod
{
    /// <summary>The PayPal vault token id.</summary>
    public string PaymentMethodId { get; set; } = string.Empty;
    public string BuyerId { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public bool Deleted { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
