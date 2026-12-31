using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public enum BillingClaimStatus
{
    /// <summary>The owner of the claim is talking to the billing provider right now.</summary>
    InProgress = 0,

    /// <summary>The provider holds the record this claim was made for.</summary>
    Completed = 1,

    /// <summary>The provider may or may not have acted; the claim still has to be settled.</summary>
    Unknown = 2
}

/// <summary>
/// The right to send one create request to the billing provider. The primary key makes a second
/// concurrent request for the same thing fail before it reaches the provider. The claim only stops
/// duplicate writes: customers and subscriptions are always read from the provider.
/// </summary>
public class BillingClaim
{
    public const int KeyLength = 64;
    public const int KindMaxLength = 32;
    public const int ReferenceMaxLength = 64;

    public string Id { get; private set; }
    public string Kind { get; private set; }
    public string Reference { get; private set; }
    public BillingClaimStatus Status { get; private set; }
    public int? ProviderId { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }

    /// <summary>Changes on every update, so that only one caller can take over or release a claim.</summary>
    public Guid Version { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    public BillingClaim(string id, string kind, string reference, DateTimeOffset claimedAt)
    {
        Guard.Against.NullOrWhiteSpace(id, nameof(id));
        Guard.Against.NullOrWhiteSpace(kind, nameof(kind));
        Guard.Against.NullOrWhiteSpace(reference, nameof(reference));

        Id = id;
        Kind = kind;
        Reference = reference;
        Status = BillingClaimStatus.InProgress;
        ClaimedAt = claimedAt;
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
}
