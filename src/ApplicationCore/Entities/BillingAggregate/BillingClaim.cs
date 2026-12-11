using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// A duplicate-prevention claim on a billing write (create a billing customer, create a subscription).
/// The claim is inserted <b>before</b> the billing provider is called; its primary key (<see cref="Id"/>) is
/// derived deterministically from what the write is for, so a second concurrent request for the same write
/// is refused by the store itself (primary-key violation) and never reaches the provider.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }
    #pragma warning restore CS8618

    public BillingClaim(string id, string userKey, string kind, string reference, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(id, nameof(id));
        Guard.Against.NullOrWhiteSpace(userKey, nameof(userKey));
        Guard.Against.NullOrWhiteSpace(kind, nameof(kind));
        Guard.Against.NullOrWhiteSpace(reference, nameof(reference));

        Id = id;
        UserKey = userKey;
        Kind = kind;
        Reference = reference;
        State = BillingClaimState.Claimed;
        CreatedAt = now;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    /// <summary>Deterministic claim key, e.g. <c>customer:{user}</c> or <c>subscription:{user}:{plan}</c>.</summary>
    public string Id { get; private set; }

    /// <summary>Normalized user name the claim belongs to (used to find a user's unsettled claims).</summary>
    public string UserKey { get; private set; }

    /// <summary><see cref="BillingClaimKinds"/> value.</summary>
    public string Kind { get; private set; }

    /// <summary>The reference sent to the billing provider; the write can be looked up by it.</summary>
    public string Reference { get; private set; }

    public BillingClaimState State { get; private set; }

    /// <summary>The provider's id for the created resource, once known.</summary>
    public int? ExternalId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Optimistic-concurrency token: a takeover of a stale/unknown claim must win this race.</summary>
    public Guid Version { get; private set; }

    public void Reclaim(DateTimeOffset now)
    {
        State = BillingClaimState.Claimed;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public void Complete(int externalId, DateTimeOffset now)
    {
        State = BillingClaimState.Completed;
        ExternalId = externalId;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        State = BillingClaimState.Unknown;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}

public enum BillingClaimState
{
    /// <summary>A request holds the claim and is (or was) talking to the provider.</summary>
    Claimed = 0,

    /// <summary>The write is known to exist at the provider; <see cref="BillingClaim.ExternalId"/> is set.</summary>
    Completed = 1,

    /// <summary>The write may or may not have landed (transport failure); must be settled by a re-read.</summary>
    Unknown = 2,
}

public static class BillingClaimKinds
{
    public const string Customer = "customer";
    public const string Subscription = "subscription";
}
