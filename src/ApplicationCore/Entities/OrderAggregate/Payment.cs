using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The slice of PayPal-owned state an order needs so a later request can act on it:
/// the PayPal order, the authorization (hold), the capture and the refunds.
/// Never holds card details.
/// </summary>
public class Payment : BaseEntity
{
#pragma warning disable CS8618 // Required by Entity Framework
    private Payment() { }

    public Payment(string currency)
    {
        Currency = currency;
        Nonce = Guid.NewGuid().ToString("N")[..12];
    }

    /// <summary>Makes this payment's PayPal request ids and invoice id unique across databases/restarts (PayPal keeps request ids for days and invoice ids forever).</summary>
    public string Nonce { get; private set; }

    public string Currency { get; private set; }

    /// <summary>Increments per authorization attempt; part of the PayPal request ids so a declined card can be retried.</summary>
    public int Attempts { get; private set; }

    public string? PayPalOrderId { get; private set; }

    public string? AuthorizationId { get; private set; }
    public string? AuthorizationStatus { get; private set; }
    public decimal? AuthorizedAmount { get; private set; }
    public DateTimeOffset? AuthorizedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public int ReauthorizationCount { get; private set; }

    /// <summary>Brand/last digits of the card used (safe description only).</summary>
    public string? CardDescription { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }
    public decimal? PayPalFee { get; private set; }
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    public string? VoidStatus { get; private set; }

    private readonly List<PaymentRefund> _refunds = new();
    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public decimal RefundedAmount => _refunds
        .Where(r => !PaymentRefund.IsFailed(r.Status))
        .Sum(r => r.Amount);

    public decimal RefundableAmount => (CapturedAmount ?? 0m) - RefundedAmount;

    public int BeginAttempt() => ++Attempts;

    public void SetPayPalOrder(string? payPalOrderId) => PayPalOrderId = payPalOrderId;

    public void SetAuthorization(string id, string status, decimal amount, DateTimeOffset? createdAt, DateTimeOffset? expiresAt, string? cardDescription = null)
    {
        AuthorizationId = id;
        AuthorizationStatus = status;
        AuthorizedAmount = amount;
        AuthorizedAt = createdAt ?? AuthorizedAt ?? DateTimeOffset.UtcNow;
        AuthorizationExpiresAt = expiresAt;
        if (cardDescription != null) CardDescription = cardDescription;
    }

    public void SetAuthorizationStatus(string status) => AuthorizationStatus = status;

    public void Reauthorized(string id, string status, DateTimeOffset? expiresAt)
    {
        AuthorizationId = id;
        AuthorizationStatus = status;
        AuthorizedAt = DateTimeOffset.UtcNow;
        AuthorizationExpiresAt = expiresAt;
        ReauthorizationCount++;
    }

    public void SetVoided(string status) { VoidStatus = status; AuthorizationStatus = status; }

    public void SetCapture(string id, string status, decimal amount, decimal? fee, decimal? net)
    {
        CaptureId = id;
        CaptureStatus = status;
        CapturedAmount = amount;
        PayPalFee = fee;
        NetAmount = net;
        CapturedAt ??= DateTimeOffset.UtcNow;
    }

    public PaymentRefund AddRefund(string idempotencyKey, string payPalRefundId, string status, decimal amount)
    {
        var r = new PaymentRefund(idempotencyKey, payPalRefundId, status, amount);
        _refunds.Add(r);
        return r;
    }
}

public class PaymentRefund : BaseEntity
{
#pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    public PaymentRefund(string idempotencyKey, string payPalRefundId, string status, decimal amount)
    {
        IdempotencyKey = idempotencyKey;
        PayPalRefundId = payPalRefundId;
        Status = status;
        Amount = amount;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string IdempotencyKey { get; private set; }
    public string PayPalRefundId { get; private set; }
    public string Status { get; private set; }
    public decimal Amount { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public static bool IsFailed(string status) =>
        string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status, "CANCELLED", StringComparison.OrdinalIgnoreCase);
}
