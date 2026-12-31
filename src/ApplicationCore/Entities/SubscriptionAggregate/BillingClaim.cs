using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum BillingClaimStatus
{
    /// <summary>A request has reserved the write and may still be running it.</summary>
    Pending = 0,

    /// <summary>The billing provider confirmed the write.</summary>
    Completed = 1,

    /// <summary>The call failed in a way that does not tell whether the provider acted.</summary>
    Unknown = 2
}

/// <summary>
/// Reserves a single "create" at the billing provider. The <see cref="Key"/> is the primary key, so the
/// store itself refuses a second reservation while the first one stands. It is written before the provider
/// is called and holds no billing state of record: the provider remains the source of truth.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    public const int MaxKeyLength = 450;

    public string Key { get; private set; }

    /// <summary>Identifies this particular reservation, so a stale holder can't release a newer one.</summary>
    public Guid Token { get; private set; }

    /// <summary>The reference sent to the provider with the write.</summary>
    public string Reference { get; private set; }

    public BillingClaimStatus Status { get; private set; }

    public int? ProviderId { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    public BillingClaim(string key, string reference, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(key, nameof(key));
        Guard.Against.NullOrWhiteSpace(reference, nameof(reference));

        Key = key;
        Reference = reference;
        Token = Guid.NewGuid();
        Status = BillingClaimStatus.Pending;
        UpdatedAt = now;
    }

    public void Complete(int providerId, DateTimeOffset now)
    {
        ProviderId = providerId;
        Status = BillingClaimStatus.Completed;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = BillingClaimStatus.Unknown;
        UpdatedAt = now;
    }
}
