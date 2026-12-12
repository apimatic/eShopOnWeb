using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Links an eShopOnWeb user to their customer record at the billing provider.
/// Keyed by the customer reference this app sends to the provider, so a second concurrent
/// "ensure customer" for the same user is refused by the store before it reaches the provider.
/// </summary>
public class BillingCustomerLink : BillingClaim
{
    /// <summary>The provider-side customer reference (unique at the provider); primary key.</summary>
    public string CustomerReference { get; private set; }

    public string UserName { get; private set; }

    /// <summary>The provider's numeric customer id, once confirmed.</summary>
    public int? ProviderCustomerId { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingCustomerLink() { }
    #pragma warning restore CS8618

    public static BillingCustomerLink Claim(string customerReference, string userName, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        return new BillingCustomerLink
        {
            CustomerReference = customerReference,
            UserName = userName,
            Status = BillingClaimStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
            Version = Guid.NewGuid(),
        };
    }

    public void Confirm(int providerCustomerId, DateTimeOffset now)
    {
        ProviderCustomerId = providerCustomerId;
        Status = BillingClaimStatus.Confirmed;
        Touch(now);
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = BillingClaimStatus.Unknown;
        Touch(now);
    }

    /// <summary>Takes over a stale claim for a fresh attempt.</summary>
    public void Restart(DateTimeOffset now)
    {
        Status = BillingClaimStatus.Pending;
        ProviderCustomerId = null;
        Touch(now);
    }
}
