using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// One user's enrolment in one plan. Composite primary key: (<see cref="BillingClaim.UserId"/>, <see cref="PlanHandle"/>),
/// so a double-submitted subscribe for the same plan never reaches the billing provider twice.
/// </summary>
public class SubscriptionClaim : BillingClaim, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
    #pragma warning restore CS8618

    public SubscriptionClaim(string userId, string planHandle, DateTimeOffset now)
        : base(userId, NewReference(), now)
    {
        PlanHandle = Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
    }

    /// <summary>The billing provider's plan (product) handle.</summary>
    public string PlanHandle { get; private set; }

    /// <summary>The billing provider's subscription id, once known.</summary>
    public int? ProviderSubscriptionId { get; private set; }

    public void MarkCompleted(int providerSubscriptionId, DateTimeOffset now)
    {
        ProviderSubscriptionId = providerSubscriptionId;
        MarkCompletedCore(now);
    }

    /// <summary>
    /// Re-use the claim for a fresh enrolment after the previous subscription ended (canceled/expired):
    /// a new reference, so the new write is distinguishable from the old one at the provider.
    /// </summary>
    public void RestartForResubscribe(DateTimeOffset now)
    {
        Reference = NewReference();
        ProviderSubscriptionId = null;
        Reclaim(now);
    }

    private static string NewReference() => $"eshop-sub-{Guid.NewGuid():N}";
}
