using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Links an eShopOnWeb user to their customer record in the billing system (Maxio).
/// The row doubles as the duplicate-prevention claim for "create customer": its primary key is
/// the user name, so a second concurrent insert for the same user is refused by the store.
/// </summary>
public class BillingCustomerLink : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingCustomerLink() { }
    #pragma warning restore CS8618

    public BillingCustomerLink(string userName, string customerReference, DateTimeOffset now)
    {
        UserName = Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        CustomerReference = Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        State = BillingClaimState.Pending;
        ClaimedAt = now;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    /// <summary>eShopOnWeb user name (the JWT name claim). Primary key = the claim.</summary>
    public string UserName { get; private set; }

    /// <summary>Deterministic reference sent to the billing system as the customer's unique reference.</summary>
    public string CustomerReference { get; private set; }

    /// <summary>The billing system's customer id, once known.</summary>
    public int? ExternalCustomerId { get; private set; }

    public BillingClaimState State { get; private set; }

    public DateTimeOffset ClaimedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Optimistic-concurrency token: taking over a stale claim changes it, so only one taker wins.</summary>
    public Guid Version { get; private set; }

    public bool IsLeaseExpired(DateTimeOffset now, TimeSpan lease) => now - ClaimedAt > lease;

    public void MarkLinked(int externalCustomerId, DateTimeOffset now)
    {
        ExternalCustomerId = externalCustomerId;
        State = BillingClaimState.Completed;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        State = BillingClaimState.Unknown;
        UpdatedAt = now;
    }

    /// <summary>Takes over a stale (expired or unknown) claim. Saving it fails if another request took it first.</summary>
    public void Reclaim(DateTimeOffset now)
    {
        State = BillingClaimState.Pending;
        ClaimedAt = now;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}
