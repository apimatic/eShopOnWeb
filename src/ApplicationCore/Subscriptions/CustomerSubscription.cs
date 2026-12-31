using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A customer's enrollment in a plan, as last reported by the billing system.
/// </summary>
public record CustomerSubscription
{
    public long Id { get; init; }

    /// <summary>Identifier assigned by eShopOnWeb; unique within the billing system.</summary>
    public string? Reference { get; init; }

    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }

    /// <summary>The recurring price of this subscription, which can differ from the plan's current price.</summary>
    public decimal Price { get; init; }

    public string? Currency { get; init; }
    public int? BillingInterval { get; init; }
    public string? BillingIntervalUnit { get; init; }
    public string State { get; init; } = string.Empty;

    /// <summary>True when the subscription is over, so its owner may subscribe to the same plan again.</summary>
    public bool HasEnded { get; init; }

    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>When the customer will next be billed; null when no further billing is scheduled.</summary>
    public DateTimeOffset? NextBillingDate { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }
}
