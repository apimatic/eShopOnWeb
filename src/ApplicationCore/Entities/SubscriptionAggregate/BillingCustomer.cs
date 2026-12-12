using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Links an eShopOnWeb user to their customer record in the billing system of record.
/// The primary key is the deterministic customer reference derived from the user name, so a second
/// concurrent "ensure customer" for the same user is refused by the store before it reaches the provider.
/// </summary>
public class BillingCustomer : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingCustomer() { }
    #pragma warning restore CS8618

    public BillingCustomer(string customerReference, string userName, DateTimeOffset now)
    {
        CustomerReference = Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        UserName = Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        State = BillingClaimState.Claimed;
        ClaimedAt = now;
        UpdatedAt = now;
    }

    public string CustomerReference { get; private set; }
    public string UserName { get; private set; }
    public int? ProviderCustomerId { get; private set; }
    public BillingClaimState State { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A claim whose writer never finished within the lease (crashed process, killed request).</summary>
    public bool IsStale(DateTimeOffset now, TimeSpan lease) =>
        State == BillingClaimState.Claimed && now - ClaimedAt > lease;

    public void Record(int providerCustomerId, DateTimeOffset now)
    {
        ProviderCustomerId = providerCustomerId;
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
