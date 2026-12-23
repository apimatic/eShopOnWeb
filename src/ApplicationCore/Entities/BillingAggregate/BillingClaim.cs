using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingClaimKind
{
    Customer = 0,
    Subscription = 1
}

public enum BillingClaimStatus
{
    /// <summary>The claim holder is still talking to the billing provider.</summary>
    Pending = 0,
    /// <summary>The billing provider holds the record; <see cref="BillingClaim.ProviderId"/> is its id.</summary>
    Completed = 1,
    /// <summary>The write was sent but its outcome could not be established. Settled by the next request for the same key.</summary>
    Unknown = 2
}

/// <summary>
/// The application's own record that one buyer is creating (or has created) one record at the billing
/// provider. The primary key is derived from what the claim is for, so the store refuses a second claim
/// for the same thing - that refusal is what stops a double-click from creating two customers or two
/// subscriptions. It is also the persisted buyer -> billing-provider mapping.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    public const int MaxKeyLength = 256;

    public string Id { get; private set; }
    public BillingClaimKind Kind { get; private set; }
    public string BuyerId { get; private set; }
    /// <summary>The reference sent to the billing provider, used to look the record up again.</summary>
    public string Reference { get; private set; }
    public string? ProductHandle { get; private set; }
    public BillingClaimStatus Status { get; private set; }
    /// <summary>The billing provider's id for the customer or subscription, once known.</summary>
    public long? ProviderId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    /// <summary>Changes on every write; updates and deletes are refused when it no longer matches.</summary>
    public string ConcurrencyStamp { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }
#pragma warning restore CS8618

    private BillingClaim(BillingClaimKind kind, string buyerId, string reference, string? productHandle, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(buyerId, nameof(buyerId));
        Guard.Against.NullOrWhiteSpace(reference, nameof(reference));

        Id = KeyFor(kind, reference);
        Guard.Against.OutOfRange(Id.Length, nameof(reference), 1, MaxKeyLength);

        Kind = kind;
        BuyerId = buyerId;
        Reference = reference;
        ProductHandle = productHandle;
        Status = BillingClaimStatus.Pending;
        CreatedAt = now;
        UpdatedAt = now;
        ConcurrencyStamp = NewStamp();
    }

    public static BillingClaim ForCustomer(string buyerId, string customerReference, DateTimeOffset now) =>
        new(BillingClaimKind.Customer, buyerId, customerReference, null, now);

    public static BillingClaim ForSubscription(string buyerId, string subscriptionReference, string productHandle, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(productHandle, nameof(productHandle));
        return new(BillingClaimKind.Subscription, buyerId, subscriptionReference, productHandle, now);
    }

    public static string KeyFor(BillingClaimKind kind, string reference) =>
        (kind == BillingClaimKind.Customer ? "customer:" : "subscription:") + reference;

    public void Complete(long providerId, DateTimeOffset now)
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

    /// <summary>
    /// True once the claim has not changed for <paramref name="staleAfter"/>: whoever held it is no
    /// longer working on it, so it may be settled by someone else.
    /// </summary>
    public bool IsStale(DateTimeOffset now, TimeSpan staleAfter) => now - UpdatedAt >= staleAfter;

    public void RenewConcurrencyStamp() => ConcurrencyStamp = NewStamp();

    private static string NewStamp() => Guid.NewGuid().ToString("N");
}
