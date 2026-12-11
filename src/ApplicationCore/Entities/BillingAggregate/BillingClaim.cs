using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Common state of a claim row. A claim is inserted <em>before</em> the billing provider is called;
/// its primary key is what stops a second caller (double-click, retry, second instance).
/// <see cref="ConcurrencyStamp"/> is an optimistic-concurrency token, so taking over a stale or
/// unknown claim is also a single atomic step.
/// </summary>
public abstract class BillingClaim
{
    #pragma warning disable CS8618 // Required by Entity Framework
    protected BillingClaim() { }
    #pragma warning restore CS8618

    protected BillingClaim(string userId, string reference, DateTimeOffset now)
    {
        UserId = Guard.Against.NullOrWhiteSpace(userId, nameof(userId));
        Reference = Guard.Against.NullOrWhiteSpace(reference, nameof(reference));
        Status = BillingClaimStatus.Pending;
        ClaimedAt = now;
        UpdatedAt = now;
        ConcurrencyStamp = Guid.NewGuid();
    }

    /// <summary>The eShopOnWeb identity user id (<c>ApplicationUser.Id</c>).</summary>
    public string UserId { get; private set; }

    /// <summary>The reference sent to the billing provider; the key used to look the write up again.</summary>
    public string Reference { get; protected set; }

    public BillingClaimStatus Status { get; private set; }

    public DateTimeOffset ClaimedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public Guid ConcurrencyStamp { get; private set; }

    /// <summary>
    /// True when the claim is <see cref="BillingClaimStatus.Pending"/> but its holder has been gone longer
    /// than <paramref name="pendingLease"/> (crashed, or its request budget long expired).
    /// </summary>
    public bool IsAbandoned(DateTimeOffset now, TimeSpan pendingLease) =>
        Status == BillingClaimStatus.Pending && now - UpdatedAt > pendingLease;

    /// <summary>Take over an <see cref="BillingClaimStatus.Unknown"/> or abandoned claim.</summary>
    public void Reclaim(DateTimeOffset now) => Transition(BillingClaimStatus.Pending, now);

    public void MarkUnknown(DateTimeOffset now) => Transition(BillingClaimStatus.Unknown, now);

    protected void MarkCompletedCore(DateTimeOffset now) => Transition(BillingClaimStatus.Completed, now);

    private void Transition(BillingClaimStatus status, DateTimeOffset now)
    {
        Status = status;
        UpdatedAt = now;
        ConcurrencyStamp = Guid.NewGuid();
    }
}
