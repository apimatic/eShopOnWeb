using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionClaimStatus
{
    /// <summary>A request is creating the subscription.</summary>
    Pending = 0,
    /// <summary>The provider holds the subscription.</summary>
    Completed = 1,
    /// <summary>The create call failed in a way that does not tell whether the provider acted.</summary>
    Unknown = 2
}

/// <summary>
/// Taken before a subscription is created. The primary key is (customer, plan), so the store refuses a
/// second concurrent subscribe. <see cref="SubscriptionReference"/> is sent to the provider and is how an
/// uncertain outcome is looked up again.
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }

    public SubscriptionClaim(string customerReference, string planHandle, DateTimeOffset claimedAt)
    {
        CustomerReference = customerReference;
        PlanHandle = planHandle;
        ClaimedAt = claimedAt;
        SubscriptionReference = $"eshop-{Guid.NewGuid():N}";
        Status = SubscriptionClaimStatus.Pending;
    }

    public string CustomerReference { get; private set; }
    public string PlanHandle { get; private set; }
    public string SubscriptionReference { get; private set; }
    public SubscriptionClaimStatus Status { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }
    public int? BillingSubscriptionId { get; private set; }

    public void Complete(int billingSubscriptionId)
    {
        BillingSubscriptionId = billingSubscriptionId;
        Status = SubscriptionClaimStatus.Completed;
    }

    public void MarkUnknown() => Status = SubscriptionClaimStatus.Unknown;
}
