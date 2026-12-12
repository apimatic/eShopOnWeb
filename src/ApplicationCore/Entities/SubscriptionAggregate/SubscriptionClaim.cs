using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A claim on "user X subscribes to plan H", written before the subscription is created at the billing
/// provider. The composite primary key (customer reference, plan handle) makes the store refuse a second
/// concurrent subscribe for the same user and plan (a double-click, a client retry, two instances racing).
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
    #pragma warning restore CS8618

    public SubscriptionClaim(string customerReference, string planHandle, string subscriptionReference, DateTimeOffset now)
    {
        CustomerReference = Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        PlanHandle = Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        SubscriptionReference = Guard.Against.NullOrWhiteSpace(subscriptionReference, nameof(subscriptionReference));
        State = BillingClaimState.Claimed;
        ClaimedAt = now;
        UpdatedAt = now;
    }

    public string CustomerReference { get; private set; }
    public string PlanHandle { get; private set; }

    /// <summary>The reference sent to the provider with the create; the key that settles an unknown outcome.</summary>
    public string SubscriptionReference { get; private set; }

    public int? ProviderSubscriptionId { get; private set; }
    public BillingClaimState State { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A claim whose writer never finished within the lease (crashed process, killed request).</summary>
    public bool IsStale(DateTimeOffset now, TimeSpan lease) =>
        State == BillingClaimState.Claimed && now - ClaimedAt > lease;

    public void Record(int providerSubscriptionId, string? providerReference, DateTimeOffset now)
    {
        ProviderSubscriptionId = providerSubscriptionId;
        if (!string.IsNullOrWhiteSpace(providerReference))
        {
            SubscriptionReference = providerReference;
        }
        State = BillingClaimState.Recorded;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        State = BillingClaimState.Unknown;
        UpdatedAt = now;
    }

    public void Reclaim(DateTimeOffset now)
    {
        State = BillingClaimState.Claimed;
        ClaimedAt = now;
        UpdatedAt = now;
    }
}
