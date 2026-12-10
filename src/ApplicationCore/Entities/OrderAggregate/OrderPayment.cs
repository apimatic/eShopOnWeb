using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The payment of an order: enough of the state PayPal owns (ids and current statuses of the hold, the capture and
/// the refunds) for any later request to act on it. Never holds card numbers — only brand and last digits.
/// </summary>
public class OrderPayment : BaseEntity
{
    public const string PayPalProvider = "PayPal";

    #pragma warning disable CS8618 // Required by Entity Framework
    private OrderPayment() { }

    public OrderPayment(string currency, decimal amount)
    {
        Provider = PayPalProvider;
        Currency = currency;
        Amount = amount;
        Status = PaymentStatus.Authorizing;
    }

    public int OrderId { get; private set; }

    public string Provider { get; private set; }

    public PaymentStatus Status { get; private set; }

    public string Currency { get; private set; }

    /// <summary>The order total that was (or is being) authorized.</summary>
    public decimal Amount { get; private set; }

    /// <summary>Request id of the current authorization attempt (the provider idempotency key).</summary>
    public string? AttemptRequestId { get; private set; }

    /// <summary>Invoice id sent to PayPal; unique per attempt and used to line PayPal's records up with this order.</summary>
    public string? InvoiceId { get; private set; }

    public int? SavedPaymentMethodId { get; private set; }

    public string? CardBrand { get; private set; }

    public string? CardLastDigits { get; private set; }

    public string? ProviderOrderId { get; private set; }

    public string? AuthorizationId { get; private set; }

    public string? AuthorizationStatus { get; private set; }

    /// <summary>When the first authorization of this payment was created (drives the reauthorization window).</summary>
    public DateTimeOffset? OriginalAuthorizedAt { get; private set; }

    /// <summary>When the current authorization was created (drives its honor period).</summary>
    public DateTimeOffset? AuthorizedAt { get; private set; }

    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }

    public DateTimeOffset? ReauthorizedAt { get; private set; }

    public string? CaptureId { get; private set; }

    public string? CaptureStatus { get; private set; }

    public decimal? CapturedAmount { get; private set; }

    public decimal? ProviderFee { get; private set; }

    public decimal? NetAmount { get; private set; }

    public DateTimeOffset? CapturedAt { get; private set; }

    public DateTimeOffset? VoidedAt { get; private set; }

    /// <summary>Caller-safe reason of the last failure.</summary>
    public string? FailureReason { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    private readonly List<PaymentRefund> _refunds = new();
    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    /// <summary>Sum of refunds that returned (or are returning) money.</summary>
    public decimal RefundedAmount => _refunds.Where(r => r.CountsAgainstBalance).Sum(r => r.Amount);

    public decimal RefundableAmount => Math.Max(0m, (CapturedAmount ?? 0m) - RefundedAmount);

    public void BeginAuthorization(string requestId, string invoiceId, decimal amount, string currency,
        int? savedPaymentMethodId, DateTimeOffset now)
    {
        AttemptRequestId = requestId;
        InvoiceId = invoiceId;
        Amount = amount;
        Currency = currency;
        SavedPaymentMethodId = savedPaymentMethodId;
        Status = PaymentStatus.Authorizing;
        FailureReason = null;
        UpdatedAt = now;
    }

    public void RecordAuthorization(AuthorizationResult result, bool approved, DateTimeOffset now)
    {
        ProviderOrderId = result.ProviderOrderId;
        AuthorizationId = result.AuthorizationId;
        AuthorizationStatus = result.AuthorizationStatus;
        AuthorizedAt = result.CreatedAt ?? now;
        OriginalAuthorizedAt ??= AuthorizedAt;
        AuthorizationExpiresAt = result.ExpiresAt;
        CardBrand = result.CardBrand ?? CardBrand;
        CardLastDigits = result.CardLastDigits ?? CardLastDigits;
        Status = approved ? PaymentStatus.Authorized : PaymentStatus.AuthorizationPending;
        FailureReason = null;
        UpdatedAt = now;
    }

    public void RecordCardDisplay(string? brand, string? lastDigits)
    {
        CardBrand = brand ?? CardBrand;
        CardLastDigits = lastDigits ?? CardLastDigits;
    }

    public void RecordAuthorizationState(AuthorizationState state, DateTimeOffset now)
    {
        AuthorizationStatus = state.Status;
        if (state.CreatedAt is not null) AuthorizedAt = state.CreatedAt;
        if (state.ExpiresAt is not null) AuthorizationExpiresAt = state.ExpiresAt;
        UpdatedAt = now;
    }

    public void MarkAuthorizationApproved(DateTimeOffset now)
    {
        Status = PaymentStatus.Authorized;
        UpdatedAt = now;
    }

    public void RecordReauthorization(AuthorizationState state, DateTimeOffset now)
    {
        AuthorizationId = state.AuthorizationId;
        AuthorizationStatus = state.Status;
        AuthorizedAt = state.CreatedAt ?? now;
        AuthorizationExpiresAt = state.ExpiresAt;
        ReauthorizedAt = now;
        UpdatedAt = now;
    }

    public void RecordCapture(CaptureResult capture, DateTimeOffset now)
    {
        CaptureId = capture.CaptureId;
        CaptureStatus = capture.Status;
        CapturedAmount = capture.Amount;
        ProviderFee = capture.ProviderFee;
        NetAmount = capture.NetAmount;
        CapturedAt = capture.CreatedAt ?? now;
        AuthorizationStatus = "CAPTURED";
        Status = string.Equals(capture.Status, "PENDING", StringComparison.OrdinalIgnoreCase)
            ? PaymentStatus.CapturePending
            : PaymentStatus.Captured;
        FailureReason = null;
        UpdatedAt = now;
    }

    public void RecordVoid(AuthorizationState state, DateTimeOffset now)
    {
        AuthorizationStatus = state.Status;
        VoidedAt = now;
        Status = PaymentStatus.Voided;
        UpdatedAt = now;
    }

    public PaymentRefund RecordRefund(RefundResult refund, string idempotencyKeyHash, DateTimeOffset now)
    {
        var existing = _refunds.FirstOrDefault(r => r.ProviderRefundId == refund.RefundId);
        if (existing is not null)
        {
            existing.UpdateStatus(refund.Status, refund.StatusReason);
        }
        else
        {
            existing = new PaymentRefund(refund.RefundId, refund.Status, refund.Amount, refund.Currency,
                idempotencyKeyHash, refund.CreatedAt ?? now, refund.StatusReason);
            _refunds.Add(existing);
        }

        var refunded = RefundedAmount;
        if (refunded <= 0m)
        {
            Status = string.Equals(CaptureStatus, "PENDING", StringComparison.OrdinalIgnoreCase)
                ? PaymentStatus.CapturePending
                : PaymentStatus.Captured;
        }
        else
        {
            Status = refunded >= (CapturedAmount ?? 0m) ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        }
        UpdatedAt = now;
        return existing;
    }

    public void MarkFailed(string reason, DateTimeOffset now)
    {
        FailureReason = reason;
        UpdatedAt = now;
        // A failed authorization attempt leaves no hold; a failed capture/void leaves the previous state intact.
        if (Status is PaymentStatus.Authorizing or PaymentStatus.OutcomeUnknown && AuthorizationId is null)
        {
            Status = PaymentStatus.Failed;
        }
    }

    public void MarkOutcomeUnknown(string reason, DateTimeOffset now)
    {
        FailureReason = reason;
        UpdatedAt = now;
        if (Status is PaymentStatus.Authorizing)
        {
            Status = PaymentStatus.OutcomeUnknown;
        }
    }
}
