using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionClaimStatus
{
    /// <summary>Claim taken; the Maxio calls are in flight, or their outcome is not yet known.</summary>
    Claimed = 0,
    /// <summary>Maxio subscription exists and its id is stored.</summary>
    Completed = 1
}

/// <summary>
/// One row per eShopOnWeb user that has started a subscription. The primary key (UserKey) is the
/// duplicate-prevention claim: it is inserted BEFORE any Maxio call, so a second concurrent request
/// is refused by the store and never reaches Maxio.
/// </summary>
public class SubscriptionClaim
{
    private SubscriptionClaim() { }

    public SubscriptionClaim(string userKey, string planHandle)
    {
        UserKey = userKey;
        PlanHandle = planHandle;
        SubscriptionReference = "eshop-sub-" + Guid.NewGuid().ToString("N");
        Status = SubscriptionClaimStatus.Claimed;
        CreatedAtUtc = DateTimeOffset.UtcNow;
        ClaimToken = Guid.NewGuid();
    }

    /// <summary>Primary key; also the Maxio customer reference.</summary>
    public string UserKey { get; private set; } = string.Empty;
    public string PlanHandle { get; private set; } = string.Empty;
    /// <summary>Reference sent to Maxio on subscription create; used to reconcile unknown outcomes.</summary>
    public string SubscriptionReference { get; private set; } = string.Empty;
    public SubscriptionClaimStatus Status { get; private set; }
    public int? MaxioCustomerId { get; private set; }
    public int? MaxioSubscriptionId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    /// <summary>Concurrency token: changed when a stale claim is taken over.</summary>
    public Guid ClaimToken { get; private set; }

    public void SetCustomer(int customerId) => MaxioCustomerId = customerId;

    public void Complete(int subscriptionId)
    {
        MaxioSubscriptionId = subscriptionId;
        Status = SubscriptionClaimStatus.Completed;
    }

    public void TakeOver()
    {
        CreatedAtUtc = DateTimeOffset.UtcNow;
        ClaimToken = Guid.NewGuid();
    }
}
