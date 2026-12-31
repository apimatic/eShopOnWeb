using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum BillingClaimState
{
    /// <summary>A write to the billing system is in progress.</summary>
    Pending,

    /// <summary>A write was sent but its result was never confirmed.</summary>
    Unknown,

    /// <summary>The write is known to have succeeded.</summary>
    Completed
}

/// <summary>
/// Marks that a billing write is being (or has been) made. The primary key on <see cref="Key"/> is what
/// stops a second request from making the same write; this is not a copy of the billing data.
/// </summary>
public class BillingClaim
{
#pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }
#pragma warning restore CS8618

    public BillingClaim(string key, string reference, DateTimeOffset now)
    {
        Key = key;
        Reference = reference;
        State = BillingClaimState.Pending;
        UpdatedAt = now;
    }

    public string Key { get; private set; }

    /// <summary>
    /// Reference sent to the billing system with the write. Also the concurrency token: whoever takes
    /// over a claim gives it a new reference, so the previous holder can no longer change it.
    /// </summary>
    public string Reference { get; private set; }

    public BillingClaimState State { get; private set; }

    public int? ProviderId { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public void Complete(int providerId, DateTimeOffset now)
    {
        State = BillingClaimState.Completed;
        ProviderId = providerId;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        State = BillingClaimState.Unknown;
        UpdatedAt = now;
    }
}
