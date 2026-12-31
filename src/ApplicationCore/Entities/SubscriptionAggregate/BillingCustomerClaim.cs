using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Taken before a billing customer is created. The primary key is the customer reference, so the store
/// refuses a second concurrent creation.
/// </summary>
public class BillingCustomerClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingCustomerClaim() { }

    public BillingCustomerClaim(string customerReference, DateTimeOffset claimedAt)
    {
        CustomerReference = customerReference;
        ClaimedAt = claimedAt;
        Token = Guid.NewGuid();
    }

    public string CustomerReference { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }
    public Guid Token { get; private set; }
    public int? BillingCustomerId { get; private set; }

    public void Complete(int billingCustomerId) => BillingCustomerId = billingCustomerId;
}
