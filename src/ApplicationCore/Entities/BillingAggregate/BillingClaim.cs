using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// A durable claim on one write to the billing provider. The row is inserted before the provider is called,
/// so the primary key refuses a second caller before it can create a duplicate customer or subscription.
/// </summary>
/// <remarks>The key is a primary key, not a unique index, because every store this app runs on enforces it.</remarks>
public class BillingClaim : IAggregateRoot
{
    public string Key { get; private set; }
    public BillingClaimKind Kind { get; private set; }
    /// <summary>The reference sent to the provider, and the one used to look the outcome up again.</summary>
    public string Reference { get; private set; }
    public BillingClaimState State { get; private set; }
    public int? ProviderId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    /// <summary>Changes on every update, so that acting on a stale copy of the row fails.</summary>
    public Guid Version { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }
#pragma warning restore CS8618

    public BillingClaim(BillingClaimKind kind, string reference, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(reference, nameof(reference));

        Key = KeyFor(kind, reference);
        Kind = kind;
        Reference = reference;
        State = BillingClaimState.InProgress;
        CreatedAt = now;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }

    public static string KeyFor(BillingClaimKind kind, string reference) =>
        $"{(kind == BillingClaimKind.Customer ? "customer" : "subscription")}:{reference}";

    public void Complete(int providerId, DateTimeOffset now)
    {
        ProviderId = providerId;
        MoveTo(BillingClaimState.Completed, now);
    }

    public void MarkUnknown(DateTimeOffset now) => MoveTo(BillingClaimState.Unknown, now);

    private void MoveTo(BillingClaimState state, DateTimeOffset now)
    {
        State = state;
        UpdatedAt = now;
        Version = Guid.NewGuid();
    }
}
