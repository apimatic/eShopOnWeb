using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public enum BillingClaimState
{
    /// <summary>A request holds the claim and is talking to the billing provider.</summary>
    Pending = 0,
    /// <summary>The provider-side object exists; <see cref="BillingClaim.ProviderId"/> holds its id.</summary>
    Completed = 1,
    /// <summary>A write was sent but its outcome could not be established; the next request settles it.</summary>
    Unknown = 2,
}

/// <summary>
/// A duplicate-prevention claim for one billing write (create customer / create subscription). The primary
/// key is the deterministic reference the write is for, so a second concurrent claim is refused by the store
/// itself before it can reach the provider. <see cref="Version"/> is a concurrency token used to take over a
/// claim (Completed / Unknown / stale Pending) atomically.
/// </summary>
public class BillingClaim
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }
    #pragma warning restore CS8618

    public BillingClaim(string key, DateTimeOffset now)
    {
        Key = key;
        State = BillingClaimState.Pending;
        Version = Guid.NewGuid();
        CreatedAt = now;
        UpdatedAt = now;
    }

    public string Key { get; private set; }
    public BillingClaimState State { get; private set; }
    public int? ProviderId { get; private set; }
    public Guid Version { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void MarkPending(DateTimeOffset now) => Transition(BillingClaimState.Pending, ProviderId, now);
    public void MarkCompleted(int providerId, DateTimeOffset now) => Transition(BillingClaimState.Completed, providerId, now);
    public void MarkUnknown(DateTimeOffset now) => Transition(BillingClaimState.Unknown, ProviderId, now);
    public void Restore(BillingClaimState state, int? providerId, DateTimeOffset now) => Transition(state, providerId, now);

    private void Transition(BillingClaimState state, int? providerId, DateTimeOffset now)
    {
        State = state;
        ProviderId = providerId;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}
