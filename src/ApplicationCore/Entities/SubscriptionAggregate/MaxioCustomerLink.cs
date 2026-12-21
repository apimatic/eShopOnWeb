using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum ClaimStatus
{
    /// <summary>The claim holder is talking to the billing system right now.</summary>
    Pending = 0,
    /// <summary>The billing system's result is recorded.</summary>
    Recorded = 1,
    /// <summary>The write may or may not have landed; the next caller must reconcile before re-sending.</summary>
    Unknown = 2
}

/// <summary>
/// Claim + record linking an eShopOnWeb user (primary key) to its Maxio customer.
/// The primary key is the duplicate guard: a second claim for the same user is refused by the store.
/// </summary>
public class MaxioCustomerLink
{
    private MaxioCustomerLink() { }

    public MaxioCustomerLink(string buyerId)
    {
        BuyerId = buyerId;
        Status = ClaimStatus.Pending;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string BuyerId { get; private set; } = null!;
    public int? MaxioCustomerId { get; private set; }
    public ClaimStatus Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void MarkPending() => Status = ClaimStatus.Pending;
    public void MarkUnknown() => Status = ClaimStatus.Unknown;
    public void MarkRecorded(int customerId)
    {
        MaxioCustomerId = customerId;
        Status = ClaimStatus.Recorded;
    }
}
