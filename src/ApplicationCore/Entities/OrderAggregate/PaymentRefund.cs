using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// One refund of an order's captured payment, as reported by the payment provider.
/// </summary>
public class PaymentRefund
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    public PaymentRefund(string providerRefundId, string idempotencyKey, decimal amount, string currency, string status, DateTimeOffset createdAt)
    {
        Guard.Against.NullOrWhiteSpace(providerRefundId, nameof(providerRefundId));
        Guard.Against.NullOrWhiteSpace(idempotencyKey, nameof(idempotencyKey));
        Guard.Against.NegativeOrZero(amount, nameof(amount));
        Guard.Against.NullOrWhiteSpace(currency, nameof(currency));

        ProviderRefundId = providerRefundId;
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        Status = status;
        CreatedAt = createdAt;
    }

    public int Id { get; private set; }

    /// <summary>PayPal's refund id.</summary>
    public string ProviderRefundId { get; private set; }

    /// <summary>The caller-supplied key the refund was requested under.</summary>
    public string IdempotencyKey { get; private set; }

    public decimal Amount { get; private set; }
    public string Currency { get; private set; }

    /// <summary>PayPal's refund status (COMPLETED, PENDING, FAILED, CANCELLED, ...).</summary>
    public string Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>A failed or cancelled refund returned no money, so it does not count against the capture.</summary>
    public bool CountsAgainstCapture =>
        !string.Equals(Status, PaymentStatuses.Refund.Failed, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(Status, PaymentStatuses.Refund.Cancelled, StringComparison.OrdinalIgnoreCase);

    public void UpdateStatus(string status)
    {
        Guard.Against.NullOrWhiteSpace(status, nameof(status));
        Status = status;
    }
}
