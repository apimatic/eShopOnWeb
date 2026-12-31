using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Reserves the right to create a subscription for one shopper. The store's primary key lets only one
/// request hold it at a time. It is removed as soon as the outcome of the request is known, and kept
/// when the billing provider may have created something that could not be confirmed.
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
#pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
#pragma warning restore CS8618

    public SubscriptionClaim(string shopperReference, string planHandle, DateTimeOffset claimedAt)
    {
        ShopperReference = Guard.Against.NullOrWhiteSpace(shopperReference);
        PlanHandle = Guard.Against.NullOrWhiteSpace(planHandle);
        ClaimedAt = claimedAt;
        Token = Guid.NewGuid();
    }

    public string ShopperReference { get; private set; }

    /// <summary>Identifies the request holding the claim; a stale holder cannot touch a newer claim.</summary>
    public Guid Token { get; private set; }

    public string PlanHandle { get; private set; }

    /// <summary>The reference sent with the subscription create, used to find it again.</summary>
    public string? SubscriptionReference { get; private set; }

    public bool OutcomeUnknown { get; private set; }

    public DateTimeOffset ClaimedAt { get; private set; }

    public void RecordSubscriptionReference(string subscriptionReference)
    {
        SubscriptionReference = Guard.Against.NullOrWhiteSpace(subscriptionReference);
    }

    public void MarkOutcomeUnknown(DateTimeOffset at)
    {
        OutcomeUnknown = true;
        ClaimedAt = at;
    }
}
