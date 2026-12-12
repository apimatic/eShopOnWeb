using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// The local claim that one shopper is enrolling in (or is enrolled in) one recurring plan at the
/// external billing system. Its primary key is (<see cref="UserReference"/>, <see cref="PlanHandle"/>),
/// so the store itself refuses a second concurrent enrollment for the same shopper and plan
/// before anything reaches the billing provider.
/// </summary>
public class SubscriptionEnrollment : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionEnrollment() { }
    #pragma warning restore CS8618

    public SubscriptionEnrollment(string userReference, string planHandle, DateTimeOffset now)
    {
        UserReference = Guard.Against.NullOrWhiteSpace(userReference, nameof(userReference));
        PlanHandle = Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        Status = EnrollmentStatus.Pending;
        // Sent to the billing provider as the subscription's own reference, so an ambiguous
        // create can be settled by looking the subscription up by it.
        SubscriptionReference = Guid.NewGuid().ToString("N");
        ClaimedAt = now;
        UpdatedAt = now;
        ConcurrencyStamp = Guid.NewGuid().ToString("N");
    }

    public string UserReference { get; private set; }
    public string PlanHandle { get; private set; }
    public EnrollmentStatus Status { get; private set; }
    public string SubscriptionReference { get; private set; }
    public int? ExternalCustomerId { get; private set; }
    public int? ExternalSubscriptionId { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Optimistic-concurrency token; rotated on every change.</summary>
    public string ConcurrencyStamp { get; private set; }

    /// <summary>
    /// A pending claim older than <paramref name="ttl"/> belongs to a request that can no longer be
    /// running (it outlived every timeout), so its outcome must be settled rather than waited on.
    /// </summary>
    public bool IsStalePending(DateTimeOffset now, TimeSpan ttl) =>
        Status == EnrollmentStatus.Pending && now - UpdatedAt > ttl;

    public void AttachCustomer(int externalCustomerId, DateTimeOffset now)
    {
        ExternalCustomerId = externalCustomerId;
        Touch(now);
    }

    public void MarkActive(int externalSubscriptionId, DateTimeOffset now)
    {
        ExternalSubscriptionId = externalSubscriptionId;
        Status = EnrollmentStatus.Active;
        Touch(now);
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = EnrollmentStatus.Unknown;
        Touch(now);
    }

    private void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        ConcurrencyStamp = Guid.NewGuid().ToString("N");
    }
}
