using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// A shopper's enrollment in a subscription plan. This app allows one subscription per shopper,
/// so the primary key is the shopper's customer reference: a second concurrent subscribe request
/// (a double-click, a client retry) is refused by the store before it reaches the billing provider.
/// </summary>
public class SubscriptionEnrollment : BillingClaim
{
    /// <summary>The shopper's provider customer reference; primary key.</summary>
    public string CustomerReference { get; private set; }

    /// <summary>The plan (provider product handle) this enrollment is for.</summary>
    public string PlanHandle { get; private set; }

    /// <summary>
    /// The reference this app sends with the create call; generated with the claim, before the call,
    /// so an ambiguous create can be looked up at the provider afterwards. May be null for a subscription
    /// adopted from the provider that was not created by this flow.
    /// </summary>
    public string? SubscriptionReference { get; private set; }

    public int? ProviderCustomerId { get; private set; }

    public int? ProviderSubscriptionId { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionEnrollment() { }
    #pragma warning restore CS8618

    public static SubscriptionEnrollment Claim(string customerReference, string planHandle, int providerCustomerId, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        return new SubscriptionEnrollment
        {
            CustomerReference = customerReference,
            PlanHandle = planHandle,
            ProviderCustomerId = providerCustomerId,
            SubscriptionReference = NewSubscriptionReference(),
            Status = BillingClaimStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
            Version = Guid.NewGuid(),
        };
    }

    public void Confirm(int providerSubscriptionId, string planHandle, string? subscriptionReference, DateTimeOffset now)
    {
        ProviderSubscriptionId = providerSubscriptionId;
        PlanHandle = planHandle;
        SubscriptionReference = subscriptionReference;
        Status = BillingClaimStatus.Confirmed;
        Touch(now);
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = BillingClaimStatus.Unknown;
        Touch(now);
    }

    /// <summary>
    /// Takes over the enrollment for a fresh attempt (the previous subscription ended, or a stale
    /// attempt was confirmed never to have been created). A new subscription reference is issued.
    /// </summary>
    public void Restart(string planHandle, int providerCustomerId, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        PlanHandle = planHandle;
        ProviderCustomerId = providerCustomerId;
        ProviderSubscriptionId = null;
        SubscriptionReference = NewSubscriptionReference();
        Status = BillingClaimStatus.Pending;
        Touch(now);
    }

    private static string NewSubscriptionReference() => "eshop-sub-" + Guid.NewGuid().ToString("N");
}
