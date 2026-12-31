using System;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// The exclusive right to perform one create at the billing provider. It is stored <b>before</b> the provider
/// is called, so its primary key is what stops a double-click (or a second server) from creating two customers
/// or two subscriptions. The provider stays the system of record: a claim is never used to answer a read.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    public BillingClaim(BillingClaimKind kind, string reference, string customerReference, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(reference, nameof(reference));
        Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));

        Id = KeyFor(kind, reference);
        Kind = kind;
        Reference = reference;
        CustomerReference = customerReference;
        Status = BillingClaimStatus.Pending;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public string Id { get; private set; }
    public BillingClaimKind Kind { get; private set; }

    /// <summary>The reference sent to the provider, and the one the write is looked up by afterwards.</summary>
    public string Reference { get; private set; }
    public string CustomerReference { get; private set; }
    public BillingClaimStatus Status { get; private set; }
    public int? ProviderId { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Concurrency token: of several requests changing the same claim, only one succeeds.</summary>
    public Guid Version { get; private set; }

    /// <summary>
    /// Fixed-length key. Hashing keeps it inside SQL Server's index limit and independent of the column's
    /// collation, however long the user name or plan handle is.
    /// </summary>
    public static string KeyFor(BillingClaimKind kind, string reference) =>
        $"{kind.ToString().ToLowerInvariant()}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reference))).ToLowerInvariant()}";

    public bool IsStale(DateTimeOffset now, TimeSpan lease) => now - UpdatedAt > lease;

    public void Complete(int providerId, DateTimeOffset now)
    {
        Status = BillingClaimStatus.Completed;
        ProviderId = providerId;
        Touch(now);
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = BillingClaimStatus.Unknown;
        Touch(now);
    }

    /// <summary>Restarts the lease on behalf of a new owner.</summary>
    public void TakeOver(DateTimeOffset now)
    {
        Status = BillingClaimStatus.Pending;
        ProviderId = null;
        Touch(now);
    }

    private void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}
