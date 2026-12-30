using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A subscription plan offered to shoppers (a Maxio product in the configured family).</summary>
public sealed class SubscriptionPlanDto
{
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long? PriceInCents { get; init; }
    public decimal? Price { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
}

/// <summary>The plans in the configured family, and whether the list is known to be complete.</summary>
public sealed class PlanCatalog
{
    public PlanCatalog(IReadOnlyList<SubscriptionPlanDto> plans, bool isComplete)
    {
        Plans = plans;
        IsComplete = isComplete;
    }

    public IReadOnlyList<SubscriptionPlanDto> Plans { get; }

    /// <summary>False when the page cap was reached before Maxio signalled the end of the list.</summary>
    public bool IsComplete { get; }
}

/// <summary>A shopper's subscription as reported by Maxio.</summary>
public sealed class SubscriptionDto
{
    public int Id { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public string? State { get; init; }
    public bool IsActive { get; init; }
    public long? PriceInCents { get; init; }
    public decimal? Price { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? NextBillingAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}

/// <summary>Result of a subscribe call: the subscription, and whether this call created it.</summary>
public sealed class SubscribeOutcome
{
    public SubscribeOutcome(SubscriptionDto subscription, bool created)
    {
        Subscription = subscription;
        Created = created;
    }

    public SubscriptionDto Subscription { get; }

    /// <summary>False when the shopper already held a subscription to the plan (a repeat).</summary>
    public bool Created { get; }
}

/// <summary>Result of a state-changing call (switch, cancel): the subscription, and whether it changed now.</summary>
public sealed class SubscriptionChangeOutcome
{
    public SubscriptionChangeOutcome(SubscriptionDto subscription, bool changed)
    {
        Subscription = subscription;
        Changed = changed;
    }

    public SubscriptionDto Subscription { get; }

    /// <summary>False when the subscription was already in the requested state (a repeat).</summary>
    public bool Changed { get; }
}
