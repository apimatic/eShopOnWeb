using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A user's enrollment in a <see cref="SubscriptionPlan"/>, as reported by the billing system.
/// </summary>
public record PlanSubscription
{
    public long Id { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public decimal Price { get; init; }
    public string? Currency { get; init; }
    public int? BillingInterval { get; init; }
    public string? BillingIntervalUnit { get; init; }
    public required string State { get; init; }

    /// <summary>
    /// False once the subscription has reached an end-of-life state such as "canceled" or "expired".
    /// </summary>
    public bool IsCurrent { get; init; }
    public bool CancelAtEndOfPeriod { get; init; }

    /// <summary>
    /// Null when no further billing is scheduled.
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}
