using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public enum BillingClaimKind
{
    Customer = 1,
    Subscription = 2
}

public enum BillingClaimState
{
    /// <summary>A request holds the claim and is writing to the provider.</summary>
    Pending = 1,

    /// <summary>The write was sent but its result was lost.</summary>
    Unknown = 2,

    /// <summary>The provider confirmed the record exists.</summary>
    Completed = 3
}

/// <summary>
/// The right to make one write to the billing provider, taken before that write is sent.
/// The primary key is what stops a second request: every store refuses a duplicate one.
/// It only guards writes; what a customer or subscription looks like is always read from the provider.
/// </summary>
public class BillingClaim
{
    public string Id { get; private set; }

    /// <summary>Which provider site the claim belongs to, so one database can never mix two sites.</summary>
    public string Scope { get; private set; }
    public BillingClaimKind Kind { get; private set; }
    public string Reference { get; private set; }
    public string CustomerReference { get; private set; }
    public BillingClaimState State { get; private set; }

    /// <summary>
    /// From this moment on, a claim whose reference the provider does not know may be taken over or removed.
    /// </summary>
    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>The provider's id of the record, once known.</summary>
    public int? ProviderId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Changes on every update, so of two requests acting on the same version only one succeeds.</summary>
    public Guid Version { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    public BillingClaim(string scope, BillingClaimKind kind, string reference, string customerReference,
        DateTimeOffset now, TimeSpan lease)
    {
        Guard.Against.NullOrEmpty(scope, nameof(scope));
        Guard.Against.NullOrEmpty(reference, nameof(reference));
        Guard.Against.NullOrEmpty(customerReference, nameof(customerReference));

        Id = KeyFor(scope, reference);
        Scope = scope;
        Kind = kind;
        Reference = reference;
        CustomerReference = customerReference;
        State = BillingClaimState.Pending;
        CreatedAt = now;
        ExpiresAt = now + lease;
        Version = Guid.NewGuid();
    }

    public static string KeyFor(string scope, string reference) => $"{scope}:{reference}";

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;

    public void Renew(DateTimeOffset now, TimeSpan lease) => MoveTo(BillingClaimState.Pending, now + lease);

    public void MarkUnknown(DateTimeOffset now, TimeSpan lease) => MoveTo(BillingClaimState.Unknown, now + lease);

    public void Complete(int providerId, DateTimeOffset now, TimeSpan lease)
    {
        ProviderId = providerId;
        MoveTo(BillingClaimState.Completed, now + lease);
    }

    private void MoveTo(BillingClaimState state, DateTimeOffset expiresAt)
    {
        State = state;
        ExpiresAt = expiresAt;
        Version = Guid.NewGuid();
    }
}
