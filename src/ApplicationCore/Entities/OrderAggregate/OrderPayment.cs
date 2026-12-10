using System;
using System.Collections.Generic;
using System.Linq;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The provider-side state of an order's payment: the hold (authorization), the capture taken at
/// fulfilment and the refunds issued against it. Carries the provider's ids and latest reported
/// statuses so any later request can act on the payment. Never holds card numbers or security codes.
/// </summary>
public class OrderPayment
{
    public const string PayPalProvider = "PayPal";

    #pragma warning disable CS8618 // Required by Entity Framework
    private OrderPayment() { }

    public OrderPayment(
        string providerOrderId,
        string invoiceId,
        string currency,
        decimal authorizedAmount,
        string authorizationId,
        string authorizationStatus,
        DateTimeOffset authorizedAt,
        DateTimeOffset? authorizationExpiresAt,
        int? paymentMethodId,
        string? cardBrand,
        string? cardLastDigits)
    {
        Guard.Against.NullOrWhiteSpace(providerOrderId, nameof(providerOrderId));
        Guard.Against.NullOrWhiteSpace(invoiceId, nameof(invoiceId));
        Guard.Against.NullOrWhiteSpace(currency, nameof(currency));
        Guard.Against.NegativeOrZero(authorizedAmount, nameof(authorizedAmount));
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));
        Guard.Against.NullOrWhiteSpace(authorizationStatus, nameof(authorizationStatus));

        Provider = PayPalProvider;
        ProviderOrderId = providerOrderId;
        InvoiceId = invoiceId;
        Currency = currency;
        AuthorizedAmount = authorizedAmount;
        AuthorizationId = authorizationId;
        OriginalAuthorizationId = authorizationId;
        AuthorizationStatus = authorizationStatus;
        AuthorizedAt = authorizedAt;
        HonorPeriodStartedAt = authorizedAt;
        AuthorizationExpiresAt = authorizationExpiresAt;
        PaymentMethodId = paymentMethodId;
        CardBrand = cardBrand;
        CardLastDigits = cardLastDigits;
    }

    public string Provider { get; private set; }

    /// <summary>PayPal's order id (the checkout order the authorization belongs to).</summary>
    public string ProviderOrderId { get; private set; }

    /// <summary>The invoice id sent to PayPal; appears in PayPal's transaction reports.</summary>
    public string InvoiceId { get; private set; }

    public string Currency { get; private set; }

    /// <summary>The amount PayPal holds — equal to the order total at pay time.</summary>
    public decimal AuthorizedAmount { get; private set; }

    /// <summary>The saved card used to pay, if any (an app id, not a provider token).</summary>
    public int? PaymentMethodId { get; private set; }
    public string? CardBrand { get; private set; }
    public string? CardLastDigits { get; private set; }

    /// <summary>The authorization currently holding the money (replaced when it is reauthorized).</summary>
    public string AuthorizationId { get; private set; }
    public string OriginalAuthorizationId { get; private set; }
    public string AuthorizationStatus { get; private set; }
    public DateTimeOffset AuthorizedAt { get; private set; }

    /// <summary>When the current authorization was created; PayPal honors the hold for a limited period after this.</summary>
    public DateTimeOffset HonorPeriodStartedAt { get; private set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; private set; }
    public int ReauthorizationCount { get; private set; }
    public DateTimeOffset? VoidedAt { get; private set; }

    public string? CaptureId { get; private set; }
    public string? CaptureStatus { get; private set; }
    public decimal? CapturedAmount { get; private set; }

    /// <summary>PayPal's fee on the capture, as PayPal reported it.</summary>
    public decimal? ProviderFee { get; private set; }

    /// <summary>Net proceeds to the merchant (captured amount minus PayPal's fee), as PayPal reported it.</summary>
    public decimal? NetAmount { get; private set; }
    public DateTimeOffset? CapturedAt { get; private set; }

    private readonly List<PaymentRefund> _refunds = new();
    public IReadOnlyCollection<PaymentRefund> Refunds => _refunds.AsReadOnly();

    public bool IsCaptured => CaptureId is not null;

    /// <summary>Everything refunded or still being refunded (failed/cancelled refunds excluded).</summary>
    public decimal RefundedAmount => _refunds.Where(r => r.CountsAgainstCapture).Sum(r => r.Amount);

    /// <summary>What can still be refunded: never more than was captured.</summary>
    public decimal RefundableAmount => Math.Max(0m, (CapturedAmount ?? 0m) - RefundedAmount);

    public void UpdateAuthorizationStatus(string status, DateTimeOffset? expiresAt)
    {
        Guard.Against.NullOrWhiteSpace(status, nameof(status));
        AuthorizationStatus = status;
        if (expiresAt is not null)
        {
            AuthorizationExpiresAt = expiresAt;
        }
    }

    public void RecordReauthorization(string authorizationId, string status, DateTimeOffset createdAt, DateTimeOffset? expiresAt)
    {
        Guard.Against.NullOrWhiteSpace(authorizationId, nameof(authorizationId));
        Guard.Against.NullOrWhiteSpace(status, nameof(status));
        AuthorizationId = authorizationId;
        AuthorizationStatus = status;
        HonorPeriodStartedAt = createdAt;
        AuthorizationExpiresAt = expiresAt;
        ReauthorizationCount++;
    }

    public void RecordVoid(string status, DateTimeOffset voidedAt)
    {
        AuthorizationStatus = status;
        VoidedAt = voidedAt;
    }

    public void RecordCapture(string captureId, string captureStatus, decimal capturedAmount, decimal? providerFee, decimal? netAmount, DateTimeOffset capturedAt)
    {
        Guard.Against.NullOrWhiteSpace(captureId, nameof(captureId));
        Guard.Against.NullOrWhiteSpace(captureStatus, nameof(captureStatus));
        CaptureId = captureId;
        CaptureStatus = captureStatus;
        CapturedAmount = capturedAmount;
        ProviderFee = providerFee;
        NetAmount = netAmount;
        CapturedAt = capturedAt;
        AuthorizationStatus = PaymentStatuses.Authorization.Captured;
    }

    public void UpdateCaptureStatus(string captureStatus)
    {
        Guard.Against.NullOrWhiteSpace(captureStatus, nameof(captureStatus));
        CaptureStatus = captureStatus;
    }

    public PaymentRefund? FindRefund(string idempotencyKey) =>
        _refunds.FirstOrDefault(r => string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));

    public PaymentRefund RecordRefund(string providerRefundId, string idempotencyKey, decimal amount, string status, DateTimeOffset createdAt)
    {
        var existing = _refunds.FirstOrDefault(r => r.ProviderRefundId == providerRefundId);
        if (existing is not null)
        {
            existing.UpdateStatus(status);
            return existing;
        }

        var refund = new PaymentRefund(providerRefundId, idempotencyKey, amount, Currency, status, createdAt);
        _refunds.Add(refund);
        return refund;
    }
}
