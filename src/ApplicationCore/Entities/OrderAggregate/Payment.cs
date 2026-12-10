using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The payment of an <see cref="Order"/>: what eShop knows about the PayPal-owned objects (the PayPal
/// order, the authorization hold, the capture and the refunds) so that a later request can act on them.
/// No card data is ever stored here — only the brand and last digits PayPal reports back.
/// </summary>
public class Payment : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private Payment() { }

    public Payment(decimal amount, string currency, DateTimeOffset now)
    {
        Amount = amount;
        Currency = currency;
        Status = PaymentStatus.Authorizing;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public int OrderId { get; private set; }

    /// <summary>The amount to hold and capture — the order total at the time of payment.</summary>
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public PaymentStatus Status { get; private set; }
    public UnsettledPaymentOperation UnsettledOperation { get; private set; }

    /// <summary>Number of authorization attempts; each attempt gets its own PayPal order and request ids.</summary>
    public int AttemptCount { get; private set; }

    /// <summary>The saved card (Buyer.PaymentMethods id) used for the current attempt, if any.</summary>
    public int? PaymentMethodId { get; private set; }
    public string? CardBrand { get; private set; }
    public string? CardLastDigits { get; private set; }

    public string? PayPalOrderId { get; private set; }
    public string? PayPalOrderStatus { get; private set; }
    /// <summary>The invoice id sent to PayPal for this attempt (used to line up PayPal's transaction records).</summary>
    public string? InvoiceId { get; private set; }

    public string? AuthorizationId { get; private set; }
    /// <summary>The first authorization of this attempt, kept when a stale one is renewed (reauthorized).</summary>
    public string? OriginalAuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public int ReauthorizationCount { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    public DateTimeOffset? VoidedAt { get; private set; }

    /// <summary>Human-readable reason of the last failure, phrased so a shopper/operator can act on it.</summary>
    public string? FailureReason { get; private set; }
    /// <summary>PayPal's debug id for the last failure — quote it to PayPal support.</summary>
    public string? PayPalDebugId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private readonly List<PaymentRefund> _refunds = new();
    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public bool CanStartNewAttempt =>
        Status is PaymentStatus.Declined or PaymentStatus.AuthorizationExpired or PaymentStatus.PayerActionRequired or PaymentStatus.Failed;

    public decimal RefundedAmount => _refunds.Where(r => r.Status == RefundStatus.Completed).Sum(r => r.Amount);

    /// <summary>Captured amount minus every refund that is not definitively failed (in flight ones included).</summary>
    public decimal RefundableAmount =>
        CapturedAmount is null ? 0m : Math.Max(0m, CapturedAmount.Value - _refunds.Where(r => r.IsReserved).Sum(r => r.Amount));

    /// <summary>Starts a new authorization attempt (first one, or after a decline / expiry).</summary>
    public void StartAttempt(decimal amount, int? paymentMethodId, string invoicePrefix, DateTimeOffset now)
    {
        Amount = amount;
        AttemptCount++;
        Status = PaymentStatus.Authorizing;
        UnsettledOperation = UnsettledPaymentOperation.Authorize;
        PaymentMethodId = paymentMethodId;
        // Unique per attempt (PayPal accounts can refuse a reused invoice id); stored, so a replay reuses it.
        InvoiceId = $"{invoicePrefix}-{AttemptCount}-{Guid.NewGuid().ToString("N")[..12]}";
        PayPalOrderId = null;
        PayPalOrderStatus = null;
        AuthorizationId = null;
        OriginalAuthorizationId = null;
        AuthorizationStatus = null;
        AuthorizedAt = null;
        AuthorizationExpiresAt = null;
        CardBrand = null;
        CardLastDigits = null;
        FailureReason = null;
        PayPalDebugId = null;
        UpdatedAt = now;
    }

    public void RecordPayPalOrder(string payPalOrderId, string? payPalOrderStatus, DateTimeOffset now)
    {
        PayPalOrderId = payPalOrderId;
        PayPalOrderStatus = payPalOrderStatus;
        UpdatedAt = now;
    }

    public void RecordCard(string? brand, string? lastDigits)
    {
        CardBrand = brand ?? CardBrand;
        CardLastDigits = lastDigits ?? CardLastDigits;
    }

    public void RecordAuthorization(string authorizationId, string payPalStatus, PaymentStatus status,
        DateTimeOffset? authorizedAt, DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        AuthorizationId = authorizationId;
        OriginalAuthorizationId ??= authorizationId;
        AuthorizationStatus = payPalStatus;
        AuthorizedAt = authorizedAt ?? now;
        AuthorizationExpiresAt = expiresAt;
        Status = status;
        UnsettledOperation = UnsettledPaymentOperation.None;
        FailureReason = null;
        PayPalDebugId = null;
        UpdatedAt = now;
    }

    public void RecordReauthorization(string authorizationId, string payPalStatus, DateTimeOffset? authorizedAt,
        DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        ReauthorizationCount++;
        RecordAuthorization(authorizationId, payPalStatus, PaymentStatus.Authorized, authorizedAt, expiresAt, now);
    }

    public void MarkAuthorizationOutcome(PaymentStatus status, string? reason, string? debugId, DateTimeOffset now)
    {
        Status = status;
        UnsettledOperation = UnsettledPaymentOperation.None;
        FailureReason = reason;
        PayPalDebugId = debugId;
        UpdatedAt = now;
    }

    public void MarkUnsettled(UnsettledPaymentOperation operation, string reason, DateTimeOffset now)
    {
        UnsettledOperation = operation;
        FailureReason = reason;
        UpdatedAt = now;
    }

    public void RecordFailure(string reason, string? debugId, DateTimeOffset now)
    {
        UnsettledOperation = UnsettledPaymentOperation.None;
        FailureReason = reason;
        PayPalDebugId = debugId;
        UpdatedAt = now;
    }

    public void RecordCapture(string captureId, string payPalStatus, bool pending, decimal capturedAmount,
        decimal? payPalFee, decimal? netAmount, DateTimeOffset? capturedAt, DateTimeOffset now)
    {
        CaptureId = captureId;
        CaptureStatus = payPalStatus;
        CapturedAmount = capturedAmount;
        PayPalFee = payPalFee;
        NetAmount = netAmount;
        CapturedAt = capturedAt ?? now;
        Status = pending ? PaymentStatus.CapturePending : PaymentStatus.Captured;
        UnsettledOperation = UnsettledPaymentOperation.None;
        FailureReason = null;
        PayPalDebugId = null;
        UpdatedAt = now;
    }

    public void RecordVoid(string payPalStatus, DateTimeOffset now)
    {
        AuthorizationStatus = payPalStatus;
        Status = PaymentStatus.Voided;
        VoidedAt = now;
        UnsettledOperation = UnsettledPaymentOperation.None;
        FailureReason = null;
        PayPalDebugId = null;
        UpdatedAt = now;
    }

    public PaymentRefund AddRefund(string idempotencyKey, decimal amount, DateTimeOffset now)
    {
        if (CaptureId is null)
            throw new InvalidOperationException("Nothing has been captured for this payment.");
        if (amount <= 0m)
            throw new ArgumentOutOfRangeException(nameof(amount), "A refund amount must be positive.");
        if (amount > RefundableAmount)
            throw new InvalidOperationException($"Refund of {amount} exceeds the refundable balance of {RefundableAmount}.");

        var refund = new PaymentRefund(idempotencyKey, amount, Currency, now);
        _refunds.Add(refund);
        UpdatedAt = now;
        return refund;
    }

    /// <summary>Re-derives the payment status from the refunds once a refund's outcome changes.</summary>
    public void RefreshRefundStatus(DateTimeOffset now)
    {
        if (CapturedAmount is null) return;
        var refunded = RefundedAmount;
        if (refunded <= 0m)
        {
            if (Status is PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded) Status = PaymentStatus.Captured;
        }
        else
        {
            Status = refunded >= CapturedAmount.Value ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        }
        UpdatedAt = now;
    }
}
