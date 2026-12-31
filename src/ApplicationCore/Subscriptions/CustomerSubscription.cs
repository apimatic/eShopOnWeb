using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A shopper's subscription, as reported by the billing system of record.
/// </summary>
public record CustomerSubscription
{
    public required long Id { get; init; }

    /// <summary>The unique reference this application assigned to the subscription, if any.</summary>
    public string? Reference { get; init; }

    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? BillingInterval { get; init; }
    public string? BillingIntervalUnit { get; init; }

    /// <summary>The provider's state, e.g. <c>active</c>, <c>past_due</c> or <c>canceled</c>.</summary>
    public required string State { get; init; }

    /// <summary>The provider is still creating the subscription, so its details are incomplete and it may yet fail.</summary>
    public bool IsPending { get; init; }

    /// <summary>False once the subscription is over for good, so the shopper may subscribe to the plan again.</summary>
    public bool IsCurrent { get; init; }

    /// <summary>When the shopper is next billed; null when no further billing is scheduled.</summary>
    public DateTimeOffset? NextBillingAt { get; init; }

    public bool CancelAtEndOfPeriod { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}
