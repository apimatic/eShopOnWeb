using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An application-owned claim for a Maxio write. The primary key makes the claim an
/// insert-or-fail guard: only the caller that wins the insert may reach Maxio.
/// </summary>
public sealed class BillingClaim : IAggregateRoot
{
    public const string StatePending = "pending";
    public const string StateCompleted = "completed";
    public const string StateFailed = "failed";
    public const string StateUnknown = "unknown";

    private BillingClaim() { }

    public BillingClaim(string key, string kind, string userName, string reference, string? planHandle = null)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("A billing claim key is required.", nameof(key));
        if (string.IsNullOrWhiteSpace(userName)) throw new ArgumentException("A billing claim user is required.", nameof(userName));

        Key = key;
        Kind = kind;
        UserName = userName;
        Reference = reference;
        PlanHandle = planHandle;
    }

    public string Key { get; private set; } = string.Empty;
    public string Kind { get; private set; } = string.Empty;
    public string UserName { get; private set; } = string.Empty;
    public string Reference { get; private set; } = string.Empty;
    public string? PlanHandle { get; private set; }
    public string State { get; private set; } = StatePending;
    public int? MaxioCustomerId { get; private set; }
    public int? MaxioSubscriptionId { get; private set; }
    public string? PlanName { get; private set; }
    public long? PriceInCents { get; private set; }
    public DateTimeOffset? NextBillingAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; private set; }

    public void CompleteCustomer(int customerId)
    {
        MaxioCustomerId = customerId;
        State = StateCompleted;
        CompletedAt = DateTimeOffset.UtcNow;
    }

    public void CompleteSubscription(int subscriptionId, string planName, long? priceInCents, DateTimeOffset? nextBillingAt)
    {
        MaxioSubscriptionId = subscriptionId;
        PlanName = planName;
        PriceInCents = priceInCents;
        NextBillingAt = nextBillingAt;
        State = StateCompleted;
        CompletedAt = DateTimeOffset.UtcNow;
    }

    public void MarkFailed() => State = StateFailed;

    /// <summary>The provider may have acted but its answer could not be established.</summary>
    public void MarkUnknown() => State = StateUnknown;
}
