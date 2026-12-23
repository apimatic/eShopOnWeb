using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingClaimKind
{
    Customer = 0,
    Subscription = 1
}

public enum BillingClaimStatus
{
    /// <summary>Its owner is talking to the billing provider.</summary>
    InProgress = 0,
    /// <summary>The write was sent, and we could not establish whether it took effect.</summary>
    Unknown = 1,
    /// <summary>The record exists at the billing provider.</summary>
    Completed = 2
}

/// <summary>
/// The exclusive right to create one record at the billing provider. The primary key is what makes it exclusive:
/// the database refuses a second claim for the same reference, across requests and across instances.
/// </summary>
public class BillingClaim
{
    public string Id { get; private set; }
    public BillingClaimKind Kind { get; private set; }
    public string Reference { get; private set; }
    public BillingClaimStatus Status { get; private set; }

    /// <summary>After this instant an unsettled claim is considered abandoned and anyone may settle it.</summary>
    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>Concurrency token: of two parties changing the same claim, only the first succeeds.</summary>
    public Guid Version { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    public BillingClaim(BillingClaimKind kind, string reference, DateTimeOffset expiresAt)
    {
        Guard.Against.NullOrWhiteSpace(reference, nameof(reference));

        Id = KeyFor(kind, reference);
        Kind = kind;
        Reference = reference;
        Status = BillingClaimStatus.InProgress;
        ExpiresAt = expiresAt;
        Version = Guid.NewGuid();
    }

    public static string KeyFor(BillingClaimKind kind, string reference) =>
        $"{kind.ToString().ToLowerInvariant()}:{reference}";

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;

    public void ChangeStatus(BillingClaimStatus status, DateTimeOffset expiresAt)
    {
        Status = status;
        ExpiresAt = expiresAt;
        Version = Guid.NewGuid();
    }
}
