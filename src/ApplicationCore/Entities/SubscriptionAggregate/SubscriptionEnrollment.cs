using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// The local record of a shopper's enrollment in a recurring plan. The billing system of record is the
/// external billing provider; this row is the application's <b>claim</b>: it is inserted (primary key =
/// <see cref="UserKey"/>) before any provider write so that a double-submit can never reach the provider
/// twice, and it remembers the provider identifiers needed to read the subscription back.
/// </summary>
public class SubscriptionEnrollment : IAggregateRoot
{
    /// <summary>Normalized eShop user name. Primary key — one enrollment per shopper.</summary>
    public string UserKey { get; private set; }

    /// <summary>Handle of the plan the shopper enrolled in (or requested, while pending).</summary>
    public string PlanHandle { get; private set; }

    /// <summary>
    /// The application-generated reference sent with the subscription create. Saved before the create so an
    /// ambiguous outcome can be settled by looking the subscription up by this reference.
    /// </summary>
    public string SubscriptionReference { get; private set; }

    public SubscriptionEnrollmentStatus Status { get; private set; }

    public int? BillingCustomerId { get; private set; }

    public int? BillingSubscriptionId { get; private set; }

    public DateTimeOffset ClaimedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionEnrollment() { }
#pragma warning restore CS8618

    public SubscriptionEnrollment(string userKey, string planHandle, string subscriptionReference, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(userKey, nameof(userKey));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        Guard.Against.NullOrWhiteSpace(subscriptionReference, nameof(subscriptionReference));

        UserKey = userKey;
        PlanHandle = planHandle;
        SubscriptionReference = subscriptionReference;
        Status = SubscriptionEnrollmentStatus.Pending;
        ClaimedAt = now;
        UpdatedAt = now;
    }

    public void AttachCustomer(int billingCustomerId, DateTimeOffset now)
    {
        BillingCustomerId = billingCustomerId;
        UpdatedAt = now;
    }

    /// <summary>The provider confirmed the subscription (created now, found by reference, or adopted).</summary>
    public void Activate(int billingSubscriptionId, string planHandle, string? subscriptionReference, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        BillingSubscriptionId = billingSubscriptionId;
        PlanHandle = planHandle;
        if (!string.IsNullOrWhiteSpace(subscriptionReference))
        {
            SubscriptionReference = subscriptionReference;
        }
        Status = SubscriptionEnrollmentStatus.Active;
        UpdatedAt = now;
    }

    /// <summary>The create may or may not have landed at the provider; it must be settled by reference.</summary>
    public void MarkOutcomeUnknown(DateTimeOffset now)
    {
        Status = SubscriptionEnrollmentStatus.Unknown;
        UpdatedAt = now;
    }

    /// <summary>
    /// True when the row has not been touched for longer than <paramref name="lease"/>: a pending claim whose
    /// request died, or an unknown outcome old enough that a provider "not found" is conclusive.
    /// </summary>
    public bool IsOlderThan(TimeSpan lease, DateTimeOffset now) => now - UpdatedAt > lease;
}
