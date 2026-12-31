using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public enum BillingClaimState
{
    /// <summary>A request holds the claim and may be writing to the billing system.</summary>
    InProgress = 0,
    /// <summary>The write was sent but its outcome could not be confirmed.</summary>
    Unknown = 1,
    /// <summary>The write is confirmed.</summary>
    Completed = 2
}

/// <summary>
/// The right to perform one billing write, stored before the write is sent so that a second request for the
/// same thing is refused by the database. It guards writes only: the billing system stays the source of truth
/// for what a shopper holds.
/// </summary>
public class BillingClaim
{
    /// <summary>What is being written. The primary key: a second insert fails in every store.</summary>
    public string Key { get; private set; }
    public BillingClaimState State { get; private set; }
    /// <summary>The reference sent (or about to be sent) to the billing system, used to look the write up again.</summary>
    public string? ProviderReference { get; private set; }
    public string? ProviderId { get; private set; }
    /// <summary>Until then the row must be respected; afterwards another request may take it over.</summary>
    public DateTimeOffset LeaseExpiresAt { get; private set; }
    /// <summary>Concurrency token, renewed on every change.</summary>
    public Guid Version { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }
#pragma warning restore CS8618

    public BillingClaim(string key, DateTimeOffset leaseExpiresAt)
    {
        Guard.Against.NullOrWhiteSpace(key, nameof(key));
        Key = key;
        Start(leaseExpiresAt);
    }

    public bool IsLeased(DateTimeOffset now) => now < LeaseExpiresAt;

    public void Start(DateTimeOffset leaseExpiresAt) => Change(BillingClaimState.InProgress, leaseExpiresAt);

    public void Send(string providerReference, DateTimeOffset leaseExpiresAt)
    {
        ProviderReference = providerReference;
        Change(BillingClaimState.InProgress, leaseExpiresAt);
    }

    public void MarkUnknown(DateTimeOffset leaseExpiresAt) => Change(BillingClaimState.Unknown, leaseExpiresAt);

    public void Complete(string? providerReference, string providerId, DateTimeOffset leaseExpiresAt)
    {
        ProviderReference = providerReference;
        ProviderId = providerId;
        Change(BillingClaimState.Completed, leaseExpiresAt);
    }

    private void Change(BillingClaimState state, DateTimeOffset leaseExpiresAt)
    {
        State = state;
        LeaseExpiresAt = leaseExpiresAt;
        Version = Guid.NewGuid();
    }
}
