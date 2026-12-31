using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionClaimStatus
{
    /// <summary>A request holds the claim and is talking to the billing system.</summary>
    InProgress,

    /// <summary>The customer write could not be confirmed. Safe to take over: customers are unique by reference.</summary>
    CustomerUnconfirmed,

    /// <summary>The subscription write could not be confirmed. Settled by reading the billing system.</summary>
    SubscriptionUnconfirmed
}

/// <summary>
/// Short-lived lock that lets only one subscribe request per shopper reach the billing system. It is not a
/// record of the subscription: the billing system is the source of truth for that.
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }

    public SubscriptionClaim(string customerReference, string planHandle, string subscriptionReference, DateTimeOffset expiresAt)
    {
        CustomerReference = Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        PlanHandle = Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        SubscriptionReference = Guard.Against.NullOrWhiteSpace(subscriptionReference, nameof(subscriptionReference));
        ExpiresAt = expiresAt;
        Status = SubscriptionClaimStatus.InProgress;
        Version = Guid.NewGuid();
    }

    /// <summary>Primary key, so the database refuses a second claim for the same shopper.</summary>
    public string CustomerReference { get; private set; }

    public string PlanHandle { get; private set; }

    /// <summary>The reference sent with the subscription, used to find it again if the reply is lost.</summary>
    public string SubscriptionReference { get; private set; }

    public SubscriptionClaimStatus Status { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>Concurrency token: changes whenever the claim changes hands.</summary>
    public Guid Version { get; private set; }

    public bool CanBeTakenOver(DateTimeOffset now) =>
        ExpiresAt <= now || Status == SubscriptionClaimStatus.CustomerUnconfirmed;

    public void TakeOver(SubscriptionClaim next)
    {
        PlanHandle = next.PlanHandle;
        SubscriptionReference = next.SubscriptionReference;
        ExpiresAt = next.ExpiresAt;
        Status = SubscriptionClaimStatus.InProgress;
        Version = next.Version;
    }

    public void MarkUnconfirmed(SubscriptionClaimStatus status) => Status = status;
}
