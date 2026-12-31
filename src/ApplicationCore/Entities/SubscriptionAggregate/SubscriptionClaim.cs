using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionClaimStatus
{
    InFlight = 0,
    Unknown = 1
}

/// <summary>
/// Held while a user's subscribe request is writing to the billing provider. The user key is the primary key,
/// so the store itself refuses a second concurrent request. It is not a record of subscriptions: the billing
/// provider is the source of truth for those.
/// </summary>
public class SubscriptionClaim
{
#pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
#pragma warning restore CS8618

    public SubscriptionClaim(string userKey, string planHandle, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(userKey, nameof(userKey));
        UserKey = userKey;
        Start(planHandle, now);
    }

    public string UserKey { get; private set; }
    public string PlanHandle { get; private set; }

    /// <summary>Reference sent with the subscription being created, used to find it again.</summary>
    public string AttemptReference { get; private set; }
    public SubscriptionClaimStatus Status { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }

    /// <summary>Concurrency token.</summary>
    public Guid Version { get; private set; }

    public void TakeOver(string planHandle, DateTimeOffset now) => Start(planHandle, now);

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = SubscriptionClaimStatus.Unknown;
        ClaimedAt = now;
        Version = Guid.NewGuid();
    }

    private void Start(string planHandle, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        PlanHandle = planHandle;
        AttemptReference = $"eshop-sub-{Guid.NewGuid():N}";
        Status = SubscriptionClaimStatus.InFlight;
        ClaimedAt = now;
        Version = Guid.NewGuid();
    }
}
