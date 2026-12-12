using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Lifecycle of a local claim that guards a write to the billing provider.
/// </summary>
public enum BillingClaimStatus
{
    /// <summary>The claim is held and the provider write is (or may be) in flight.</summary>
    Pending = 0,

    /// <summary>The provider confirmed the write; the provider id is recorded on the claim.</summary>
    Confirmed = 1,

    /// <summary>
    /// The provider write was sent but its outcome could not be established (connection lost, timeout,
    /// unreadable response) and the read-back failed too. Settled by the next call that touches the claim.
    /// </summary>
    Unknown = 2,
}

/// <summary>
/// Base for claims that stop the same provider write being requested twice. The claim row is written
/// <b>before</b> the provider call; its primary key makes the store refuse a second, concurrent claim.
/// <see cref="Version"/> is an optimistic-concurrency token so that taking over a stale claim is also
/// refused when two callers race for it.
/// </summary>
public abstract class BillingClaim
{
    public BillingClaimStatus Status { get; protected set; }

    public DateTimeOffset CreatedAt { get; protected set; }

    public DateTimeOffset UpdatedAt { get; protected set; }

    /// <summary>Optimistic-concurrency token; changes on every state transition.</summary>
    public Guid Version { get; protected set; }

    protected void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    /// <summary>
    /// True when a <see cref="BillingClaimStatus.Pending"/> claim has been held longer than any single
    /// provider write can take, i.e. its owner died or gave up without settling it.
    /// </summary>
    public bool IsStale(DateTimeOffset now, TimeSpan pendingTimeout) =>
        Status == BillingClaimStatus.Unknown ||
        (Status == BillingClaimStatus.Pending && now - UpdatedAt > pendingTimeout);
}
