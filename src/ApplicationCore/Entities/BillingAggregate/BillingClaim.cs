using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// The right to perform one write at the billing provider. The reference is the primary key, so the
/// database refuses a second claim for the same write before that second caller reaches the provider.
/// The provider stays the source of truth for customers and subscriptions; a claim only guards writes.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    /// <summary>
    /// How long a claim is honoured after its last change. Must stay above the longest time one write
    /// can take, including the look-up that settles it.
    /// </summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    public string Reference { get; private set; }
    public BillingClaimKind Kind { get; private set; }
    public BillingClaimState State { get; private set; }
    public long? ProviderId { get; private set; }
    public DateTimeOffset LeaseExpiresAt { get; private set; }

    /// <summary>Concurrency token: changes on every transition, so only one caller can win each one.</summary>
    public Guid Version { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    public BillingClaim(string reference, BillingClaimKind kind, DateTimeOffset now)
    {
        Guard.Against.NullOrEmpty(reference, nameof(reference));
        Reference = reference;
        Kind = kind;
        MoveTo(BillingClaimState.Pending, now);
    }

    public bool IsLeaseExpired(DateTimeOffset now) => LeaseExpiresAt <= now;

    public void TakeOver(DateTimeOffset now)
    {
        ProviderId = null;
        MoveTo(BillingClaimState.Pending, now);
    }

    public void Complete(long providerId, DateTimeOffset now)
    {
        ProviderId = providerId;
        MoveTo(BillingClaimState.Completed, now);
    }

    public void MarkUnknown(DateTimeOffset now) => MoveTo(BillingClaimState.Unknown, now);

    private void MoveTo(BillingClaimState state, DateTimeOffset now)
    {
        State = state;
        LeaseExpiresAt = now + Lease;
        Version = Guid.NewGuid();
    }
}
