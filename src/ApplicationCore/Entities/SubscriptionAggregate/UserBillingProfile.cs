using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Links an eShopOnWeb user (keyed by their stable username, which the JWT carries) to the
/// Maxio Advanced Billing customer this application created or re-linked for them.
/// The row's primary key IS the claim that serializes customer creation for the user:
/// the store refuses a second insert before any provider call is made.
/// </summary>
public class UserBillingProfile : IAggregateRoot
{
    public string UserId { get; private set; }

    /// <summary>Stable, app-generated Maxio customer reference (derived from the username, so it survives store loss).</summary>
    public string MaxioReference { get; private set; }

    public int? MaxioCustomerId { get; private set; }

    public SubscriptionClaimStatus Status { get; private set; }

    public DateTimeOffset ClaimedAt { get; private set; }

    public DateTimeOffset? SettledAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
        private UserBillingProfile() { }
#pragma warning restore CS8618

    public UserBillingProfile(string userId, string maxioReference)
    {
        UserId = userId;
        MaxioReference = maxioReference;
        Status = SubscriptionClaimStatus.Claimed;
        ClaimedAt = DateTimeOffset.UtcNow;
    }

    public void MarkActive(int maxioCustomerId)
    {
        MaxioCustomerId = maxioCustomerId;
        Status = SubscriptionClaimStatus.Active;
        SettledAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Takes over a stale claim whose previous owner never settled it.</summary>
    public void TakeOver()
    {
        Status = SubscriptionClaimStatus.Claimed;
        ClaimedAt = DateTimeOffset.UtcNow;
        SettledAt = null;
    }
}