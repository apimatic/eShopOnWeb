using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Local record of the intent to perform one billing write. The primary key makes the claim
/// exclusive: a second caller asking for the same write is refused by the store before it can
/// reach the billing provider. The provider remains the source of truth for what was actually created.
/// </summary>
public class SubscriptionClaim
{
    public string Key { get; private set; }

    /// <summary>Reference sent to the billing provider, used to find the record again.</summary>
    public string ProviderReference { get; private set; }

    public int? ProviderId { get; private set; }
    public SubscriptionClaimState State { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Concurrency token, so a stale caller cannot change or release a newer claim.</summary>
    public Guid Version { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
#pragma warning restore CS8618

    public SubscriptionClaim(string key, string providerReference, DateTimeOffset now)
    {
        Key = Guard.Against.NullOrWhiteSpace(key, nameof(key));
        ProviderReference = Guard.Against.NullOrWhiteSpace(providerReference, nameof(providerReference));
        State = SubscriptionClaimState.Pending;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public void Complete(int providerId, DateTimeOffset now)
    {
        ProviderId = providerId;
        Transition(SubscriptionClaimState.Completed, now);
    }

    /// <summary>The write may or may not have happened at the provider.</summary>
    public void MarkUnknown(DateTimeOffset now) => Transition(SubscriptionClaimState.Unknown, now);

    private void Transition(SubscriptionClaimState state, DateTimeOffset now)
    {
        State = state;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}

public enum SubscriptionClaimState
{
    Pending = 0,
    Completed = 1,
    Unknown = 2
}
