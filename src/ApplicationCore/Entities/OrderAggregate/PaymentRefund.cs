using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// A refund issued against an order's captured payment.
/// </summary>
public class PaymentRefund : BaseEntity
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    public PaymentRefund(string providerRefundId, string providerStatus, decimal amount, string currency,
        string idempotencyKeyHash, DateTimeOffset createdAt, string? statusReason)
    {
        ProviderRefundId = providerRefundId;
        ProviderStatus = providerStatus;
        Amount = amount;
        Currency = currency;
        IdempotencyKeyHash = idempotencyKeyHash;
        CreatedAt = createdAt;
        StatusReason = statusReason;
    }

    public int OrderPaymentId { get; private set; }

    /// <summary>PayPal's refund id.</summary>
    public string ProviderRefundId { get; private set; }

    /// <summary>PayPal's refund status, verbatim (COMPLETED, PENDING, FAILED, CANCELLED).</summary>
    public string ProviderStatus { get; private set; }

    public string? StatusReason { get; private set; }

    public decimal Amount { get; private set; }

    public string Currency { get; private set; }

    /// <summary>Hash of the caller-supplied idempotency key (the raw key is never stored).</summary>
    public string IdempotencyKeyHash { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>
    /// A refund that PayPal reports as failed or cancelled returned no money and does not count against the
    /// refundable balance.
    /// </summary>
    public bool CountsAgainstBalance =>
        !string.Equals(ProviderStatus, "FAILED", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(ProviderStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase);

    public void UpdateStatus(string providerStatus, string? statusReason)
    {
        ProviderStatus = providerStatus;
        StatusReason = statusReason;
    }
}
