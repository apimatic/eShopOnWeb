using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

public class PaymentRefund : BaseEntity
{
    public string IdempotencyKey { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public RefundState State { get; private set; }
    public string? ProviderRefundId { get; private set; }
    public string? ProviderStatus { get; private set; }
    public string? FailureReason { get; private set; }
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentRefund() { }

    internal PaymentRefund(string idempotencyKey, decimal amount, string currency)
    {
        Guard.Against.NullOrEmpty(idempotencyKey, nameof(idempotencyKey));
        Guard.Against.NegativeOrZero(amount, nameof(amount));
        IdempotencyKey = idempotencyKey;
        Amount = amount;
        Currency = currency;
        State = RefundState.Requested;
        RequestedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Counts against the refundable balance unless the provider definitely did not move the money.</summary>
    public bool ReservesFunds => State != RefundState.Failed;

    internal void Record(string providerRefundId, string? providerStatus, decimal? amount, RefundState state, string? failureReason = null)
    {
        ProviderRefundId = providerRefundId;
        ProviderStatus = providerStatus;
        if (amount is > 0) Amount = amount.Value;
        State = state;
        FailureReason = failureReason;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    internal void MarkFailed(string reason)
    {
        State = RefundState.Failed;
        FailureReason = reason;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    internal void MarkUnknown()
    {
        State = RefundState.OutcomeUnknown;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

public enum RefundState
{
    Requested = 0,
    Pending = 1,
    Completed = 2,
    Failed = 3,
    OutcomeUnknown = 4
}
