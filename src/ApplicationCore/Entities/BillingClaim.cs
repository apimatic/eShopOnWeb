using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Reserves the right to create one object (a customer or a subscription) at the billing provider.
/// It is inserted before the provider is called, and the primary key is what refuses a second,
/// concurrent request for the same object. It only guards writes: the provider stays the source of truth for reads.
/// </summary>
public class BillingClaim
{
    /// <summary>The deterministic reference the provider object is created with. Primary key.</summary>
    public string Reference { get; private set; }

    public BillingClaimStatus Status { get; private set; }

    /// <summary>Identifies the request that holds the claim. Concurrency token, so only one request can take over a stale claim.</summary>
    public Guid AttemptToken { get; private set; }

    public DateTimeOffset ClaimedAt { get; private set; }

    /// <summary>The provider's id for the created object, once known.</summary>
    public string? ProviderId { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }
#pragma warning restore CS8618

    public BillingClaim(string reference, DateTimeOffset claimedAt)
    {
        Reference = Guard.Against.NullOrWhiteSpace(reference, nameof(reference));
        ClaimedAt = claimedAt;
        AttemptToken = Guid.NewGuid();
        Status = BillingClaimStatus.Pending;
    }

    public void TakeOver(DateTimeOffset claimedAt)
    {
        ClaimedAt = claimedAt;
        AttemptToken = Guid.NewGuid();
        Status = BillingClaimStatus.Pending;
        ProviderId = null;
    }

    public void Complete(string providerId)
    {
        ProviderId = Guard.Against.NullOrWhiteSpace(providerId, nameof(providerId));
        Status = BillingClaimStatus.Completed;
    }

    public void MarkOutcomeUnknown() => Status = BillingClaimStatus.OutcomeUnknown;
}

public enum BillingClaimStatus
{
    /// <summary>A request is calling the provider right now, or died while doing so.</summary>
    Pending = 0,

    /// <summary>The provider object exists.</summary>
    Completed = 1,

    /// <summary>The provider call failed in a way that leaves open whether it took effect.</summary>
    OutcomeUnknown = 2
}
