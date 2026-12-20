using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

/// <summary>
/// Lifecycle of the application-owned claim that protects a subscribe operation
/// from being sent to the billing provider twice.
/// </summary>
public enum SubscriptionClaimStatus
{
    Pending,
    Unknown,
    Completed
}

/// <summary>
/// A claim keyed by the authenticated eShopOnWeb user. It is written before any
/// Maxio write so a second concurrent request is refused by the store rather
/// than by the provider.
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    private SubscriptionClaim()
    {
    }

    public SubscriptionClaim(string userId, string customerReference, string subscriptionReference)
    {
        UserId = userId;
        CustomerReference = customerReference;
        SubscriptionReference = subscriptionReference;
        Status = SubscriptionClaimStatus.Pending;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>The stable identity from the caller's JWT; this is the primary key.</summary>
    public string UserId { get; private set; } = string.Empty;

    /// <summary>Deterministic Maxio customer reference derived from <see cref="UserId"/>.</summary>
    public string CustomerReference { get; private set; } = string.Empty;

    /// <summary>Deterministic Maxio subscription reference derived from <see cref="UserId"/>.</summary>
    public string SubscriptionReference { get; private set; } = string.Empty;

    public int? MaxioCustomerId { get; private set; }

    public int? MaxioSubscriptionId { get; private set; }

    public string? PlanHandle { get; private set; }

    public SubscriptionClaimStatus Status { get; private set; }

    public string? LastFailure { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void RecordCustomer(int customerId)
    {
        MaxioCustomerId = customerId;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void RecordSubscription(int subscriptionId, string planHandle)
    {
        MaxioSubscriptionId = subscriptionId;
        PlanHandle = planHandle;
        Status = SubscriptionClaimStatus.Completed;
        LastFailure = null;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void MarkUnknown(string reason)
    {
        Status = SubscriptionClaimStatus.Unknown;
        LastFailure = reason;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }
}
