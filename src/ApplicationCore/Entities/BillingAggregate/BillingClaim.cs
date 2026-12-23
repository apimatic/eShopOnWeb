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
    /// <summary>Someone is working on it until <see cref="BillingClaim.LeaseExpiresAt"/>.</summary>
    Pending = 1,

    /// <summary>The record exists in the billing system as <see cref="BillingClaim.ProviderId"/>.</summary>
    Completed = 2,

    /// <summary>The create was sent but its result is not known.</summary>
    Unknown = 3
}

/// <summary>
/// The exclusive right to create one record (a customer, or a customer's subscription to a plan) in the billing
/// system. Its primary key is derived from what is being created, so the store itself refuses a second claim.
/// </summary>
public class BillingClaim : IAggregateRoot
{
#pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }
#pragma warning restore CS8618

    public BillingClaim(string id, BillingClaimKind kind, DateTimeOffset now, TimeSpan lease)
    {
        Id = Guard.Against.NullOrWhiteSpace(id, nameof(id));
        Kind = kind;
        Status = BillingClaimStatus.Pending;
        LeaseExpiresAt = now + lease;
        Version = Guid.NewGuid();
    }

    public string Id { get; private set; }
    public BillingClaimKind Kind { get; private set; }
    public BillingClaimStatus Status { get; private set; }
    public DateTimeOffset LeaseExpiresAt { get; private set; }

    /// <summary>The reference the create is sent with; the billing system is searched by it when the result is lost.</summary>
    public string? ProviderReference { get; private set; }

    /// <summary>When the create was last sent. Saved before sending.</summary>
    public DateTimeOffset? SentAt { get; private set; }

    public int? ProviderId { get; private set; }

    /// <summary>Concurrency token: only one of several concurrent updates succeeds.</summary>
    public Guid Version { get; private set; }

    public bool HasUnsettledWrite => SentAt is not null && ProviderId is null;

    public bool IsHeld(DateTimeOffset now) => Status == BillingClaimStatus.Pending && now < LeaseExpiresAt;

    public void TakeOver(DateTimeOffset now, TimeSpan lease)
    {
        Status = BillingClaimStatus.Pending;
        LeaseExpiresAt = now + lease;
        Version = Guid.NewGuid();
    }

    public void MarkSending(string providerReference, DateTimeOffset now)
    {
        ProviderReference = Guard.Against.NullOrWhiteSpace(providerReference, nameof(providerReference));
        ProviderId = null;
        SentAt = now;
        Version = Guid.NewGuid();
    }

    /// <summary>The create that was sent certainly did not take effect, so the claim can simply be released.</summary>
    public void ForgetWrite()
    {
        ProviderReference = null;
        SentAt = null;
    }

    public void Complete(int providerId, string? providerReference)
    {
        ProviderId = providerId;
        ProviderReference = providerReference ?? ProviderReference;
        Status = BillingClaimStatus.Completed;
        Version = Guid.NewGuid();
    }

    /// <summary>Gives the claim up without losing what is known about an earlier write.</summary>
    public void Suspend()
    {
        Status = ProviderId is not null ? BillingClaimStatus.Completed : BillingClaimStatus.Unknown;
        Version = Guid.NewGuid();
    }
}
