using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingCustomerLinkStatus
{
    /// <summary>Claimed: a request is ensuring the billing customer exists.</summary>
    Pending = 0,

    /// <summary>The billing customer id is known.</summary>
    Linked = 1,
}

/// <summary>
/// Maps an eShopOnWeb shopper to their customer in the billing system. The primary key is the
/// customer reference, so inserting this row is the claim that stops two requests creating two customers.
/// </summary>
public class BillingCustomerLink
{
#pragma warning disable CS8618 // Required by Entity Framework
    private BillingCustomerLink() { }
#pragma warning restore CS8618

    public BillingCustomerLink(string customerReference, DateTimeOffset claimedAt)
    {
        CustomerReference = customerReference;
        Status = BillingCustomerLinkStatus.Pending;
        ClaimedAt = claimedAt;
        Version = Guid.NewGuid();
    }

    public string CustomerReference { get; private set; }
    public int? BillingCustomerId { get; private set; }
    public BillingCustomerLinkStatus Status { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }

    /// <summary>Concurrency token: every state change rotates it, so two racing takeovers cannot both win.</summary>
    public Guid Version { get; private set; }

    public void MarkLinked(int billingCustomerId)
    {
        BillingCustomerId = billingCustomerId;
        Status = BillingCustomerLinkStatus.Linked;
        Version = Guid.NewGuid();
    }

    /// <summary>Takes over a stale pending claim left behind by a request that never finished.</summary>
    public void Reclaim(DateTimeOffset claimedAt)
    {
        Status = BillingCustomerLinkStatus.Pending;
        ClaimedAt = claimedAt;
        Version = Guid.NewGuid();
    }
}
