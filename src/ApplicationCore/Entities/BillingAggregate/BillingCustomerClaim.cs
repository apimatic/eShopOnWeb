using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Links an eShopOnWeb user to their billing-provider customer. Primary key: <see cref="BillingClaim.UserId"/>,
/// so at most one customer is ever created per user.
/// </summary>
public class BillingCustomerClaim : BillingClaim, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingCustomerClaim() { }
    #pragma warning restore CS8618

    public BillingCustomerClaim(string userId, DateTimeOffset now)
        : base(userId, ReferenceFor(userId), now)
    {
    }

    /// <summary>The billing provider's customer id, once known.</summary>
    public int? ProviderCustomerId { get; private set; }

    /// <summary>The customer reference sent to the billing provider for a user. Stable for the user's lifetime.</summary>
    public static string ReferenceFor(string userId) => $"eshop-user-{userId}";

    public void MarkCompleted(int providerCustomerId, DateTimeOffset now)
    {
        ProviderCustomerId = providerCustomerId;
        MarkCompletedCore(now);
    }
}
