using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// A claim on one write to the billing provider. It is stored before the provider is called and its key is the primary
/// key, so the database refuses a second request for the same write. Once completed it records which provider entity
/// belongs to the shopper.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    public BillingClaim(string key, string subscriberReference, string providerReference, string? planHandle, DateTimeOffset now)
    {
        Key = Guard.Against.NullOrEmpty(key, nameof(key));
        SubscriberReference = Guard.Against.NullOrEmpty(subscriberReference, nameof(subscriberReference));
        ProviderReference = Guard.Against.NullOrEmpty(providerReference, nameof(providerReference));
        PlanHandle = planHandle;
        Set(BillingClaimState.InProgress, now);
    }

    /// <summary>Primary key: the kind of write plus the reference it carries.</summary>
    public string Key { get; private set; }

    public string SubscriberReference { get; private set; }

    /// <summary>The reference sent to the provider; the write can be looked up there by it.</summary>
    public string ProviderReference { get; private set; }

    /// <summary>The plan being subscribed to, or null when the claim is for the customer record.</summary>
    public string? PlanHandle { get; private set; }

    public BillingClaimState State { get; private set; }

    /// <summary>The provider's id, known once the claim is completed.</summary>
    public int? ProviderId { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Concurrency token: only one request can move a claim on from the state it read.</summary>
    public Guid Version { get; private set; }

    public void Complete(int providerId, DateTimeOffset now)
    {
        ProviderId = providerId;
        Set(BillingClaimState.Completed, now);
    }

    public void MarkUnknown(DateTimeOffset now) => Set(BillingClaimState.Unknown, now);

    /// <summary>Restarts an abandoned claim on behalf of a new request.</summary>
    public void Restart(DateTimeOffset now)
    {
        ProviderId = null;
        Set(BillingClaimState.InProgress, now);
    }

    private void Set(BillingClaimState state, DateTimeOffset now)
    {
        State = state;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}
