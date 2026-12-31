using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Reserves the right to perform one write at the billing provider. The key is deterministic and is the
/// primary key, so the database refuses a second claim for the same write before it can reach the provider.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    public string Id { get; private set; }

    public BillingClaimState State { get; private set; }

    public DateTimeOffset ClaimedAt { get; private set; }

    /// <summary>
    /// Identifies the current holder. It is the concurrency token: a holder whose claim was taken over can
    /// no longer change it, and only one of several competing takeovers succeeds.
    /// </summary>
    public Guid HolderId { get; private set; }

    /// <summary>The provider's id for the created resource, once known.</summary>
    public string? ProviderId { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    public BillingClaim(string id, DateTimeOffset claimedAt)
    {
        Guard.Against.NullOrWhiteSpace(id, nameof(id));

        Id = id;
        State = BillingClaimState.Pending;
        ClaimedAt = claimedAt;
        HolderId = Guid.NewGuid();
    }

    public void TakeOver(DateTimeOffset claimedAt)
    {
        State = BillingClaimState.Pending;
        ClaimedAt = claimedAt;
        HolderId = Guid.NewGuid();
        ProviderId = null;
    }

    public void Complete(string providerId)
    {
        Guard.Against.NullOrWhiteSpace(providerId, nameof(providerId));

        State = BillingClaimState.Completed;
        ProviderId = providerId;
    }

    public void MarkOutcomeUnknown() => State = BillingClaimState.Unknown;
}
