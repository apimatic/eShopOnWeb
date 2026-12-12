using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Links an eShopOnWeb shopper to their customer record in the billing system. Its primary key is the shopper's
/// billing customer reference, so at most one link — and therefore at most one customer creation — can be in
/// flight per shopper.
/// </summary>
public class BillingCustomerLink : BillingClaim, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingCustomerLink() { }
    #pragma warning restore CS8618

    public BillingCustomerLink(string customerReference, DateTimeOffset now, TimeSpan lease)
    {
        CustomerReference = Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        StartPending(now, lease);
    }

    public string CustomerReference { get; private set; }

    /// <summary>The billing system's customer id, once known.</summary>
    public int? BillingCustomerId { get; private set; }

    public void MarkLinked(int billingCustomerId, DateTimeOffset now)
    {
        BillingCustomerId = billingCustomerId;
        Complete(now);
    }
}
