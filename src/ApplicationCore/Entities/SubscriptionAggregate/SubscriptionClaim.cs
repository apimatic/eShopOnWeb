using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionClaimStatus
{
    /// <summary>A subscribe request is running.</summary>
    InProgress = 0,

    /// <summary>A write was sent to the billing system and it is not known whether it took effect.</summary>
    Unknown = 1
}

/// <summary>
/// Held while a shopper's subscribe request is in flight so that a second request (a double-click,
/// a client retry, another instance) is refused before it reaches the billing system. The primary
/// key on <see cref="ClaimKey"/> is what enforces that. A claim is deleted as soon as the outcome is known.
/// </summary>
public class SubscriptionClaim
{
    public string ClaimKey { get; private set; }

    /// <summary>The reference sent with the new subscription, used to find it again.</summary>
    public string SubscriptionReference { get; private set; }

    public SubscriptionClaimStatus Status { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Optimistic concurrency token: changes on every update.</summary>
    public Guid Version { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
    #pragma warning restore CS8618

    public SubscriptionClaim(string claimKey, string subscriptionReference, DateTimeOffset now)
    {
        ClaimKey = claimKey;
        SubscriptionReference = subscriptionReference;
        Status = SubscriptionClaimStatus.InProgress;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = SubscriptionClaimStatus.Unknown;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public void Restart(string subscriptionReference, DateTimeOffset now)
    {
        SubscriptionReference = subscriptionReference;
        Status = SubscriptionClaimStatus.InProgress;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}
