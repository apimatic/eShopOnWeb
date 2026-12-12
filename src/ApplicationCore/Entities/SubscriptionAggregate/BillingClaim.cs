using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A durable "claim" taken in the application's own store <b>before</b> a write to the billing system, so a
/// second request for the same thing (double-click, client retry, a second instance) is refused by the store's
/// primary key instead of reaching the billing system. The claim carries a lease so a claim left behind by a
/// crashed request is taken over (and reconciled) rather than blocking the shopper forever.
/// </summary>
public abstract class BillingClaim
{
    public BillingClaimStatus Status { get; protected set; }
    public DateTimeOffset LeaseExpiresAt { get; protected set; }
    public DateTimeOffset CreatedAt { get; protected set; }
    public DateTimeOffset UpdatedAt { get; protected set; }

    /// <summary>Optimistic-concurrency token: two requests racing to take over the same claim cannot both win.</summary>
    public Guid ConcurrencyStamp { get; protected set; }

    protected void StartPending(DateTimeOffset now, TimeSpan lease)
    {
        Status = BillingClaimStatus.Pending;
        CreatedAt = now;
        LeaseExpiresAt = now + lease;
        Touch(now);
    }

    public bool IsCompleted => Status == BillingClaimStatus.Completed;

    /// <summary>True while another request is (or may still be) working on this claim.</summary>
    public bool IsHeldByLiveRequest(DateTimeOffset now) => Status == BillingClaimStatus.Pending && LeaseExpiresAt > now;

    /// <summary>
    /// Re-acquires an abandoned (lease expired) or unsettled claim. The caller must persist the change with an
    /// optimistic-concurrency check and must reconcile against the billing system before writing.
    /// </summary>
    public bool TryTakeOver(DateTimeOffset now, TimeSpan lease)
    {
        if (IsCompleted || IsHeldByLiveRequest(now))
        {
            return false;
        }

        Status = BillingClaimStatus.Pending;
        LeaseExpiresAt = now + lease;
        Touch(now);
        return true;
    }

    /// <summary>Records that the billing write may have landed; the next request reconciles it.</summary>
    public void MarkOutcomeUnknown(DateTimeOffset now)
    {
        Status = BillingClaimStatus.OutcomeUnknown;
        LeaseExpiresAt = now;
        Touch(now);
    }

    protected void Complete(DateTimeOffset now)
    {
        Status = BillingClaimStatus.Completed;
        LeaseExpiresAt = now;
        Touch(now);
    }

    protected void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        ConcurrencyStamp = Guid.NewGuid();
    }
}
