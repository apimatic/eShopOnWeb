using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// One row per shopper that serialises the writes made to the billing provider on their behalf.
/// Holding the claim is what stops a double-submit from creating two customers or two subscriptions.
/// The billing provider remains the system of record; this is not a copy of the subscription.
/// </summary>
public class SubscriptionClaim
{
    /// <summary>
    /// How long a claim may stay in progress before it is considered abandoned (e.g. the process died).
    /// </summary>
    public static readonly TimeSpan AbandonedAfter = TimeSpan.FromMinutes(2);

#pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
#pragma warning restore CS8618

    public SubscriptionClaim(string userReference, DateTimeOffset now)
    {
        UserReference = userReference;
        Take(now);
    }

    public string UserReference { get; private set; }
    public SubscriptionClaimStatus Status { get; private set; }

    /// <summary>Optimistic concurrency token; changes on every write.</summary>
    public Guid Version { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>
    /// Reference of a subscription create that was sent but whose outcome is not yet confirmed.
    /// </summary>
    public string? PendingSubscriptionReference { get; private set; }

    public DateTimeOffset? PendingSince { get; private set; }

    public bool IsAvailable(DateTimeOffset now) =>
        Status != SubscriptionClaimStatus.InProgress || now - UpdatedAt > AbandonedAfter;

    public void Take(DateTimeOffset now) => Touch(SubscriptionClaimStatus.InProgress, now);

    public void BeginSubscriptionCreate(string subscriptionReference, DateTimeOffset now)
    {
        PendingSubscriptionReference = subscriptionReference;
        PendingSince = now;
        Touch(SubscriptionClaimStatus.InProgress, now);
    }

    /// <summary>The provider confirmed the pending write either way (created, or definitely refused).</summary>
    public void ConfirmOutcome(DateTimeOffset now)
    {
        PendingSubscriptionReference = null;
        PendingSince = null;
        Touch(Status, now);
    }

    public void Release(bool outcomeUnknown, DateTimeOffset now) => Touch(
        outcomeUnknown || PendingSubscriptionReference is not null
            ? SubscriptionClaimStatus.Unknown
            : SubscriptionClaimStatus.Settled,
        now);

    private void Touch(SubscriptionClaimStatus status, DateTimeOffset now)
    {
        Status = status;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}
