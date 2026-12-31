using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A claim on one write to the billing provider, taken before the call is made so that a second
/// request for the same thing (a double-click, a retry) is stopped before it reaches the provider.
/// The primary key is what rejects the second claim. It lasts only as long as the write is in
/// flight or unconfirmed, and is not a record of what the shopper owns: the billing provider is
/// the system of record for that.
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    public string Key { get; private set; }
    public SubscriptionClaimStatus Status { get; private set; }

    /// <summary>Changes every time the claim changes hands; used as the concurrency token.</summary>
    public Guid OwnerToken { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }

    public SubscriptionClaim(string key, Guid ownerToken, DateTimeOffset now)
    {
        Key = key;
        OwnerToken = ownerToken;
        Status = SubscriptionClaimStatus.Pending;
        UpdatedAt = now;
    }

    public void TakeOver(Guid ownerToken, DateTimeOffset now)
    {
        OwnerToken = ownerToken;
        Status = SubscriptionClaimStatus.Pending;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = SubscriptionClaimStatus.Unknown;
        UpdatedAt = now;
    }
}

public enum SubscriptionClaimStatus
{
    /// <summary>A request holds the claim and is calling the provider.</summary>
    Pending = 0,

    /// <summary>The call failed in a way that leaves it unknown whether the provider acted.</summary>
    Unknown = 1
}
