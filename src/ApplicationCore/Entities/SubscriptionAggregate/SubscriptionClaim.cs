using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionClaimStatus
{
    /// <summary>A request is currently enrolling this shopper.</summary>
    InProgress = 0,

    /// <summary>A write to the billing system may or may not have happened.</summary>
    OutcomeUnknown = 1
}

/// <summary>
/// The right to enroll one shopper. The customer reference is the primary key, so the store refuses a
/// second concurrent enrollment before anything is sent to the billing system. A row only exists while
/// an enrollment is running or unsettled; the billing system stays the record of subscriptions.
/// </summary>
public class SubscriptionClaim : IAggregateRoot
{
    public string CustomerReference { get; private set; }
    public string PlanHandle { get; private set; }
    public string? SubscriptionReference { get; private set; }
    public SubscriptionClaimStatus Status { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Changes when the claim is taken over, so the previous holder can no longer alter it.</summary>
    public Guid ClaimToken { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
#pragma warning restore CS8618

    public SubscriptionClaim(string customerReference, string planHandle, DateTimeOffset now)
    {
        Guard.Against.NullOrWhiteSpace(customerReference, nameof(customerReference));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        CustomerReference = customerReference;
        PlanHandle = planHandle;
        Status = SubscriptionClaimStatus.InProgress;
        UpdatedAt = now;
        ClaimToken = Guid.NewGuid();
    }

    /// <summary>Records the reference of the subscription about to be created, so it can be found again.</summary>
    public void StartSubscriptionAttempt(string subscriptionReference, DateTimeOffset now)
    {
        SubscriptionReference = subscriptionReference;
        UpdatedAt = now;
    }

    public void MarkOutcomeUnknown(DateTimeOffset now)
    {
        Status = SubscriptionClaimStatus.OutcomeUnknown;
        UpdatedAt = now;
    }

    public void TakeOver(string planHandle, DateTimeOffset now)
    {
        PlanHandle = planHandle;
        SubscriptionReference = null;
        Status = SubscriptionClaimStatus.InProgress;
        UpdatedAt = now;
        ClaimToken = Guid.NewGuid();
    }
}
