using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingClaimStatus
{
    /// <summary>A request currently owns the claim and may be writing to the billing provider.</summary>
    InProgress = 0,

    /// <summary>The last write guarded by this claim is known to have succeeded.</summary>
    Completed = 1,

    /// <summary>The last write may or may not have reached the billing provider.</summary>
    Unknown = 2
}

/// <summary>
/// Application-owned lock around one billing write (for example "subscribe user X to plan Y").
/// The primary key rejects a second first-time claim and <see cref="Version"/> rejects a second re-claim,
/// so two concurrent requests can never both reach the billing provider.
/// </summary>
public class BillingClaim
{
    public string Key { get; private set; }
    public BillingClaimStatus Status { get; private set; }

    /// <summary>The reference sent to the billing provider, used to look up a write whose outcome is unknown.</summary>
    public string? ProviderReference { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Concurrency token; changes every time ownership changes.</summary>
    public Guid Version { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }
#pragma warning restore CS8618

    public BillingClaim(string key, DateTimeOffset now)
    {
        Key = key;
        Status = BillingClaimStatus.InProgress;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public void Reacquire(DateTimeOffset now)
    {
        Status = BillingClaimStatus.InProgress;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public void RecordReference(string reference) => ProviderReference = reference;

    public void Settle(BillingClaimStatus status, DateTimeOffset at)
    {
        Status = status;
        UpdatedAt = at;
    }
}
