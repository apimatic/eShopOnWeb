using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Claim + record of one user's enrollment in one plan. The primary key
/// ("<paramref name="UserId"/>:<paramref name="ProductHandle"/>) IS the duplicate-prevention
/// claim: the store refuses a second insert for the same user+plan before any provider call.
/// The deterministic <see cref="Reference"/> is the value sent to Maxio on CreateSubscription
/// and the key used to re-read (reconcile) the subscription when a write's outcome is unknown.
/// Cached provider columns let the API answer from local state without re-reading Maxio.
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    public string ClaimKey { get; private set; }

    public string UserId { get; private set; }

    public string ProductHandle { get; private set; }

    public string Reference { get; private set; }

    public int? MaxioSubscriptionId { get; private set; }

    public SubscriptionClaimStatus Status { get; private set; }

    public string? State { get; private set; }

    public long? ProductPriceInCents { get; private set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; private set; }

    public DateTimeOffset? CreatedAt { get; private set; }

    public DateTimeOffset ClaimedAt { get; private set; }

    public DateTimeOffset? SettledAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
#pragma warning restore CS8618

    public SubscriptionClaim(string claimKey, string userId, string productHandle, string reference)
    {
        ClaimKey = claimKey;
        UserId = userId;
        ProductHandle = productHandle;
        Reference = reference;
        Status = SubscriptionClaimStatus.Claimed;
        ClaimedAt = DateTimeOffset.UtcNow;
    }

    public void Adopt(
        int maxioSubscriptionId,
        string? state,
        long? productPriceInCents,
        DateTimeOffset? currentPeriodEndsAt,
        DateTimeOffset? createdAt)
    {
        MaxioSubscriptionId = maxioSubscriptionId;
        State = state;
        ProductPriceInCents = productPriceInCents;
        CurrentPeriodEndsAt = currentPeriodEndsAt;
        CreatedAt = createdAt;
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