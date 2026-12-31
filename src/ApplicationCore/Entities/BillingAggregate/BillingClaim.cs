using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingClaimKind
{
    Customer = 1,
    Subscription = 2
}

public enum BillingClaimStatus
{
    /// <summary>A request is creating the record right now.</summary>
    Pending = 1,

    /// <summary>The create was sent but whether it took effect could not be established.</summary>
    Unknown = 2,

    /// <summary>The record exists in the billing system.</summary>
    Completed = 3
}

/// <summary>
/// The exclusive right to create one record in the billing system. It is stored before the create is sent,
/// and its primary key is the record's reference, so the database refuses the second of two duplicate
/// requests before it reaches the billing system. It is not a copy of the billing data.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    public string Reference { get; private set; }
    public BillingClaimKind Kind { get; private set; }
    public BillingClaimStatus Status { get; private set; }
    public int? ProviderId { get; private set; }
    public DateTimeOffset LeaseExpiresAt { get; private set; }

    /// <summary>Concurrency token: of two requests changing the same claim, only one succeeds.</summary>
    public Guid Version { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    public BillingClaim(string reference, BillingClaimKind kind, DateTimeOffset leaseExpiresAt)
    {
        Reference = Guard.Against.NullOrEmpty(reference, nameof(reference));
        Kind = kind;
        Status = BillingClaimStatus.Pending;
        LeaseExpiresAt = leaseExpiresAt;
        Version = Guid.NewGuid();
    }

    public bool IsLeaseExpired(DateTimeOffset now) => now >= LeaseExpiresAt;

    public void Complete(int providerId)
    {
        Status = BillingClaimStatus.Completed;
        ProviderId = providerId;
        Version = Guid.NewGuid();
    }

    public void MarkUnknown()
    {
        Status = BillingClaimStatus.Unknown;
        Version = Guid.NewGuid();
    }

    public void Renew(DateTimeOffset leaseExpiresAt)
    {
        Status = BillingClaimStatus.Pending;
        ProviderId = null;
        LeaseExpiresAt = leaseExpiresAt;
        Version = Guid.NewGuid();
    }
}
