using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// The right to perform one write at the billing provider. The row is inserted before the provider is
/// called and its primary key refuses a second caller, so a double-click never reaches the provider twice.
/// It only guards writes; the provider stays the source of truth for reads.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    public BillingClaim(string id, BillingClaimKind kind, string ownerReference, string reference, string? planHandle, DateTimeOffset now)
    {
        Id = Guard.Against.NullOrWhiteSpace(id, nameof(id));
        Kind = kind;
        OwnerReference = Guard.Against.NullOrWhiteSpace(ownerReference, nameof(ownerReference));
        Reference = Guard.Against.NullOrWhiteSpace(reference, nameof(reference));
        PlanHandle = planHandle;
        SetStatus(BillingClaimStatus.InFlight, now);
    }

    public string Id { get; private set; }
    public BillingClaimKind Kind { get; private set; }

    /// <summary>The billing customer reference of the user the write is for.</summary>
    public string OwnerReference { get; private set; }

    /// <summary>The reference sent to the provider, by which the outcome can be looked up again.</summary>
    public string Reference { get; private set; }
    public string? PlanHandle { get; private set; }
    public BillingClaimStatus Status { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Concurrency token: two callers can never both take over the same abandoned claim.</summary>
    public Guid Version { get; private set; }

    public void SetStatus(BillingClaimStatus status, DateTimeOffset now)
    {
        Status = status;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}

public enum BillingClaimKind
{
    Customer = 1,
    Subscription = 2
}

public enum BillingClaimStatus
{
    /// <summary>The provider is being called.</summary>
    InFlight = 1,

    /// <summary>The call ended without telling us whether the provider acted.</summary>
    Unknown = 2,

    /// <summary>The provider holds the record.</summary>
    Completed = 3
}
