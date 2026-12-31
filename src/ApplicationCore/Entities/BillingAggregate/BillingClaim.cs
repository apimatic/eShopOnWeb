using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// A claim on one write to the billing provider, taken before the provider is called.
/// The provider reference is the primary key, so the store itself refuses a second claim
/// for the same customer or subscription. The provider stays the system of record.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    /// <summary>
    /// How long a write may stay unsettled before it is safe to treat it as never having happened.
    /// Must be comfortably longer than the time one subscribe request can take.
    /// </summary>
    public static readonly TimeSpan SettlementWindow = TimeSpan.FromMinutes(2);

    public string Reference { get; private set; }
    public BillingClaimKind Kind { get; private set; }
    public BillingClaimStatus Status { get; private set; }

    /// <summary>The provider's id for the customer or subscription, once known.</summary>
    public int? ProviderId { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }

    /// <summary>Concurrency token: changes on every update.</summary>
    public Guid Version { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    public BillingClaim(string reference, BillingClaimKind kind, DateTimeOffset claimedAt)
    {
        Guard.Against.NullOrWhiteSpace(reference, nameof(reference));
        Reference = reference;
        Kind = kind;
        ClaimedAt = claimedAt;
        Status = BillingClaimStatus.Pending;
        Version = Guid.NewGuid();
    }

    public void Complete(int providerId)
    {
        ProviderId = providerId;
        Status = BillingClaimStatus.Completed;
        Version = Guid.NewGuid();
    }

    public void MarkUnknown()
    {
        Status = BillingClaimStatus.Unknown;
        Version = Guid.NewGuid();
    }

    /// <summary>Restarts the claim for a new owner.</summary>
    public void Renew(DateTimeOffset now)
    {
        ProviderId = null;
        Status = BillingClaimStatus.Pending;
        ClaimedAt = now;
        Version = Guid.NewGuid();
    }

    public bool IsPastSettlementWindow(DateTimeOffset now) => now - ClaimedAt >= SettlementWindow;
}

public enum BillingClaimKind
{
    Customer = 0,
    Subscription = 1
}

public enum BillingClaimStatus
{
    /// <summary>A request is working on it (or died doing so).</summary>
    Pending = 0,
    Completed = 1,
    /// <summary>The provider call ended without telling us whether it took effect.</summary>
    Unknown = 2
}
