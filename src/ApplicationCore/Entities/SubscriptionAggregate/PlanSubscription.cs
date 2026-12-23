using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A shopper's subscription to a <see cref="SubscriptionPlan"/>, as reported by the billing system of record.
/// </summary>
public sealed record PlanSubscription
{
    // "End of life" states after which a shopper may sign up for the same plan again. Everything else
    // (active, trialing, past_due, on_hold, ...) is still a current subscription that can come back to
    // good standing, so a second signup for the same plan would be a duplicate.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public required long Id { get; init; }

    /// <summary>The billing system's lifecycle state, e.g. <c>active</c>, <c>past_due</c>, <c>canceled</c>.</summary>
    public required string State { get; init; }

    public required long CustomerId { get; init; }

    public long? PlanId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public string? ProductFamilyHandle { get; init; }

    /// <summary>The recurring amount this subscription is actually billed (may differ from the plan's current list price).</summary>
    public required long PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }

    /// <summary>When the billing system will next assess (bill) the subscription.</summary>
    public DateTimeOffset? NextBillingAt { get; init; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public string? PaymentCollectionMethod { get; init; }

    /// <summary>True once the subscription has reached an end-of-life state and will not bill again.</summary>
    public bool IsEnded => _endedStates.Contains(State);

    /// <summary>True while the billing system is still creating the subscription (a transient state).</summary>
    public bool IsBeingCreated => string.Equals(State, "pending", StringComparison.OrdinalIgnoreCase);

    public bool IsForPlan(SubscriptionPlan plan) =>
        (PlanId.HasValue && PlanId.Value == plan.Id) ||
        string.Equals(PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase);
}
