using System;
using System.Collections.Generic;
using System.Linq;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// The money side of an <see cref="OrderAggregate.Order"/>: the hold (authorization), the capture and the refunds,
/// with the provider's ids and last known status for each, so any later request can act on them.
/// </summary>
public class OrderPayment : BaseEntity, IAggregateRoot
{
    public int OrderId { get; private set; }
    public string BuyerId { get; private set; }

    /// <summary>
    /// Random, never reused reference for this payment. Provider idempotency keys and the provider-side invoice id are
    /// derived from it — never from <see cref="OrderId"/>, which an in-memory store restarts at 1.
    /// </summary>
    public string Reference { get; private set; }

    public string Currency { get; private set; }
    public decimal Amount { get; private set; }
    public PaymentStatus Status { get; private set; }

    /// <summary>The operation whose outcome is unknown when <see cref="Status"/> is <see cref="PaymentStatus.OutcomeUnknown"/>.</summary>
    public PaymentOperation? PendingOperation { get; private set; }

    /// <summary>Incremented on every new authorization attempt (after a decline or an expired hold).</summary>
    public int Attempt { get; private set; }

    public int? PaymentMethodId { get; private set; }
    public string? CardBrand { get; private set; }
    public string? CardLastDigits { get; private set; }

    public string? ProviderOrderId { get; private set; }
    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    /// <summary>When the first hold of this attempt was placed (bounds how long it can be renewed).</summary>
    public DateTimeOffset? OriginalAuthorizationAt { get; private set; }
    /// <summary>When the current hold (original or renewed) was placed.</summary>
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public int ReauthorizationCount { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? ProviderFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    public string? LastError { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private readonly List<PaymentRefund> _refunds = new();
    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    #pragma warning disable CS8618 // Required by Entity Framework
    private OrderPayment() { }

    public OrderPayment(int orderId, string buyerId, decimal amount, string currency)
    {
        Guard.Against.NegativeOrZero(orderId, nameof(orderId));
        Guard.Against.NullOrEmpty(buyerId, nameof(buyerId));
        Guard.Against.NegativeOrZero(amount, nameof(amount));
        Guard.Against.NullOrEmpty(currency, nameof(currency));
        OrderId = orderId;
        BuyerId = buyerId;
        Amount = amount;
        Currency = currency;
        Reference = Guid.NewGuid().ToString("N");
        Status = PaymentStatus.Authorizing;
        Attempt = 0;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Provider idempotency key of the current authorization attempt.</summary>
    public string AuthorizeRequestId => $"{Reference}-a{Attempt}";

    /// <summary>Provider-side invoice id of the current attempt (unique per attempt at the provider).</summary>
    public string InvoiceId => $"eshop-{Reference}-{Attempt}";

    /// <summary>Whether a new authorization attempt may start (nothing is held and no money moved).</summary>
    public bool CanStartNewAttempt =>
        Status is PaymentStatus.Declined or PaymentStatus.ActionRequired or PaymentStatus.AuthorizationExpired;

    public bool HoldsFunds => Status is PaymentStatus.Authorized or PaymentStatus.AuthorizationPending;

    public void BeginAuthorization(decimal amount, string currency, int? paymentMethodId, string? lastDigits)
    {
        if (Status != PaymentStatus.Authorizing && !CanStartNewAttempt)
        {
            throw new InvalidOperationException($"Payment for order {OrderId} is {Status}; a new authorization cannot start.");
        }

        if (CanStartNewAttempt)
        {
            Attempt++;
        }

        Amount = amount;
        Currency = currency;
        PaymentMethodId = paymentMethodId;
        CardLastDigits = lastDigits;
        CardBrand = null;
        ProviderOrderId = null;
        AuthorizationId = null;
        AuthorizationStatus = null;
        OriginalAuthorizationAt = null;
        AuthorizedAt = null;
        AuthorizationExpiresAt = null;
        ReauthorizationCount = 0;
        LastError = null;
        PendingOperation = null;
        Status = PaymentStatus.Authorizing;
        Touch();
    }

    public void RecordProviderOrder(string? providerOrderId, string? cardBrand, string? cardLastDigits)
    {
        ProviderOrderId = providerOrderId ?? ProviderOrderId;
        CardBrand = cardBrand ?? CardBrand;
        CardLastDigits = cardLastDigits ?? CardLastDigits;
        Touch();
    }

    public void RecordAuthorization(string authorizationId, string? providerStatus, bool held, bool pending,
        DateTimeOffset? createdAt, DateTimeOffset? expiresAt)
    {
        Guard.Against.NullOrEmpty(authorizationId, nameof(authorizationId));
        AuthorizationId = authorizationId;
        AuthorizationStatus = providerStatus;
        AuthorizedAt = createdAt ?? DateTimeOffset.UtcNow;
        OriginalAuthorizationAt ??= AuthorizedAt;
        AuthorizationExpiresAt = expiresAt;
        PendingOperation = null;
        LastError = null;
        Status = held ? PaymentStatus.Authorized : pending ? PaymentStatus.AuthorizationPending : PaymentStatus.Declined;
        Touch();
    }

    public void RecordReauthorization(string authorizationId, string? providerStatus, DateTimeOffset? createdAt, DateTimeOffset? expiresAt)
    {
        Guard.Against.NullOrEmpty(authorizationId, nameof(authorizationId));
        AuthorizationId = authorizationId;
        AuthorizationStatus = providerStatus;
        AuthorizedAt = createdAt ?? DateTimeOffset.UtcNow;
        AuthorizationExpiresAt = expiresAt ?? AuthorizationExpiresAt;
        ReauthorizationCount++;
        Touch();
    }

    public void RecordAuthorizationStatus(string? providerStatus)
    {
        AuthorizationStatus = providerStatus;
        Touch();
    }

    public void MarkDeclined(string reason)
    {
        Status = PaymentStatus.Declined;
        LastError = reason;
        PendingOperation = null;
        Touch();
    }

    public void MarkActionRequired(string reason)
    {
        Status = PaymentStatus.ActionRequired;
        LastError = reason;
        PendingOperation = null;
        Touch();
    }

    public void MarkAuthorizationExpired(string reason)
    {
        Status = PaymentStatus.AuthorizationExpired;
        LastError = reason;
        PendingOperation = null;
        Touch();
    }

    public void MarkOutcomeUnknown(PaymentOperation operation, string detail)
    {
        Status = PaymentStatus.OutcomeUnknown;
        PendingOperation = operation;
        LastError = detail;
        Touch();
    }

    public void BeginCapture()
    {
        EnsureHold("captured");
        Status = PaymentStatus.Capturing;
        Touch();
    }

    /// <summary>The capture did not happen (refused); the hold is still in place.</summary>
    public void AbortCapture(string reason)
    {
        Status = PaymentStatus.Authorized;
        LastError = reason;
        PendingOperation = null;
        Touch();
    }

    public void RecordCapture(string captureId, string? providerStatus, bool completed, decimal? amount,
        decimal? fee, decimal? net)
    {
        Guard.Against.NullOrEmpty(captureId, nameof(captureId));
        CaptureId = captureId;
        CaptureStatus = providerStatus;
        CapturedAmount = amount ?? Amount;
        ProviderFee = fee ?? ProviderFee;
        NetAmount = net ?? NetAmount;
        CapturedAt ??= DateTimeOffset.UtcNow;
        AuthorizationStatus = "CAPTURED";
        Status = completed ? PaymentStatus.Captured : PaymentStatus.CapturePending;
        PendingOperation = null;
        LastError = null;
        Touch();
    }

    public void BeginVoid()
    {
        EnsureHold("released");
        Status = PaymentStatus.Voiding;
        Touch();
    }

    public void AbortVoid(string reason)
    {
        Status = PaymentStatus.Authorized;
        LastError = reason;
        PendingOperation = null;
        Touch();
    }

    public void RecordVoided(string? providerStatus)
    {
        AuthorizationStatus = providerStatus ?? "VOIDED";
        Status = PaymentStatus.Voided;
        PendingOperation = null;
        LastError = null;
        Touch();
    }

    public bool IsCaptured => Status is PaymentStatus.Captured or PaymentStatus.CapturePending
        or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded;

    /// <summary>Captured money not yet returned or reserved by an in-flight refund.</summary>
    public decimal RefundableAmount =>
        IsCaptured ? Math.Max(0m, (CapturedAmount ?? 0m) - _refunds.Where(r => r.ReservesFunds).Sum(r => r.Amount)) : 0m;

    public PaymentRefund? FindRefund(string idempotencyKey) =>
        _refunds.FirstOrDefault(r => r.IdempotencyKey == idempotencyKey);

    public PaymentRefund RequestRefund(string idempotencyKey, decimal amount)
    {
        if (!IsCaptured || CaptureId is null)
        {
            throw new InvalidOperationException($"Payment for order {OrderId} has not been captured; nothing can be refunded.");
        }
        if (FindRefund(idempotencyKey) is not null)
        {
            throw new InvalidOperationException($"A refund with key '{idempotencyKey}' already exists.");
        }
        if (amount <= 0 || amount > RefundableAmount)
        {
            throw new InvalidOperationException(
                $"Refund amount {amount} must be greater than zero and at most the refundable {RefundableAmount} {Currency}.");
        }

        var refund = new PaymentRefund(idempotencyKey, amount, Currency);
        _refunds.Add(refund);
        Touch();
        return refund;
    }

    public void RecordRefund(PaymentRefund refund, string providerRefundId, string? providerStatus, decimal? amount, RefundState state, string? failureReason = null)
    {
        refund.Record(providerRefundId, providerStatus, amount, state, failureReason);
        UpdateRefundedStatus();
    }

    public void RecordRefundFailed(PaymentRefund refund, string reason)
    {
        refund.MarkFailed(reason);
        UpdateRefundedStatus();
    }

    public void RecordRefundUnknown(PaymentRefund refund)
    {
        refund.MarkUnknown();
        Touch();
    }

    public decimal RefundedAmount => _refunds.Where(r => r.State == RefundState.Completed || r.State == RefundState.Pending).Sum(r => r.Amount);

    private void UpdateRefundedStatus()
    {
        if (!IsCaptured) return;
        var refunded = RefundedAmount;
        if (refunded <= 0)
        {
            Status = CaptureStatus == "PENDING" ? PaymentStatus.CapturePending : PaymentStatus.Captured;
        }
        else
        {
            Status = refunded >= (CapturedAmount ?? Amount) ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
        }
        Touch();
    }

    private void EnsureHold(string verb)
    {
        if (AuthorizationId is null || !(Status is PaymentStatus.Authorized or PaymentStatus.AuthorizationPending or PaymentStatus.OutcomeUnknown
            or PaymentStatus.Capturing or PaymentStatus.Voiding))
        {
            throw new InvalidOperationException($"Payment for order {OrderId} is {Status}; there is no hold to be {verb}.");
        }
    }

    private void Touch() => UpdatedAt = DateTimeOffset.UtcNow;
}

public enum PaymentOperation
{
    Authorize = 0,
    Capture = 1,
    Void = 2,
    Reauthorize = 3
}
