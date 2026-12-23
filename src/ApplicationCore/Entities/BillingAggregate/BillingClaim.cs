using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// An application-owned claim on ONE write to the billing provider (creating a customer or a subscription).
/// The claim row is inserted BEFORE the provider is called and its primary key is the deterministic reference
/// that is also sent to the provider, so a second caller asking for the same thing (a double-click, a client
/// retry, another instance) is refused by the store before it can reach the provider.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    /// <summary>Primary key. The same value is sent to the billing provider as the record's reference.</summary>
    public string Reference { get; private set; }

    public BillingClaimKind Kind { get; private set; }

    /// <summary>The eShop buyer the claim belongs to (same identity as Basket.BuyerId / Order.BuyerId).</summary>
    public string BuyerId { get; private set; }

    /// <summary>The plan being subscribed to; null for customer claims.</summary>
    public string? PlanHandle { get; private set; }

    public BillingClaimState State { get; private set; }

    /// <summary>The provider's id for the customer / subscription once the write is confirmed.</summary>
    public int? ProviderId { get; private set; }

    /// <summary>Concurrency token: changes whenever the claim changes hands (see <see cref="TakeOver"/>).</summary>
    public Guid ClaimToken { get; private set; }

    public DateTimeOffset ClaimedAt { get; private set; }

    public DateTimeOffset? SettledAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }
#pragma warning restore CS8618

    private BillingClaim(string reference, BillingClaimKind kind, string buyerId, string? planHandle, DateTimeOffset now)
    {
        Reference = Guard.Against.NullOrWhiteSpace(reference, nameof(reference));
        BuyerId = Guard.Against.NullOrWhiteSpace(buyerId, nameof(buyerId));
        Kind = kind;
        PlanHandle = planHandle;
        State = BillingClaimState.Pending;
        ClaimToken = Guid.NewGuid();
        ClaimedAt = now;
    }

    public static BillingClaim ForCustomer(string reference, string buyerId, DateTimeOffset now) =>
        new(reference, BillingClaimKind.Customer, buyerId, null, now);

    public static BillingClaim ForSubscription(string reference, string buyerId, string planHandle, DateTimeOffset now) =>
        new(reference, BillingClaimKind.Subscription, buyerId, Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle)), now);

    public void Complete(int providerId, DateTimeOffset now)
    {
        ProviderId = providerId;
        State = BillingClaimState.Completed;
        SettledAt = now;
    }

    public void MarkUnknown()
    {
        State = BillingClaimState.Unknown;
    }

    /// <summary>
    /// Re-arms an abandoned claim for a new holder. Rotating <see cref="ClaimToken"/> makes the store refuse
    /// every other caller that read the same stale row.
    /// </summary>
    public void TakeOver(DateTimeOffset now)
    {
        State = BillingClaimState.Pending;
        ProviderId = null;
        SettledAt = null;
        ClaimToken = Guid.NewGuid();
        ClaimedAt = now;
    }

    /// <summary>
    /// True when the claim was never confirmed and its holder had more than <paramref name="after"/> to finish —
    /// the holder is gone (crash, restart) and the claim may be taken over.
    /// </summary>
    public bool IsAbandoned(DateTimeOffset now, TimeSpan after) =>
        State != BillingClaimState.Completed && now - ClaimedAt > after;
}
