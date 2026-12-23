using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to. Sourced from the billing system of record;
/// the <see cref="Handle"/> is the stable identifier (numeric ids are not stable across re-seeds).
/// </summary>
public sealed record SubscriptionPlan
{
    public required string Handle { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public long PriceInCents { get; init; }

    /// <summary>ISO 4217 code of the billing site's currency, when the billing system reports one.</summary>
    public string? Currency { get; init; }
    public int Interval { get; init; }

    /// <summary>Unit of <see cref="Interval"/> as reported by the billing system (e.g. <c>month</c>, <c>day</c>).</summary>
    public string? IntervalUnit { get; init; }
    public long? InitialChargeInCents { get; init; }
    public long? TrialPriceInCents { get; init; }
    public int? TrialInterval { get; init; }
    public string? TrialIntervalUnit { get; init; }

    /// <summary>True when the plan is configured to require a payment method at signup.</summary>
    public bool RequiresPaymentMethod { get; init; }
}

/// <summary>The customer record held by the billing system for an eShopOnWeb buyer.</summary>
public sealed record BillingCustomer(long Id, string? Reference, string? Email);

/// <summary>A subscription as reported by the billing system of record.</summary>
public sealed record BillingSubscription
{
    public required long Id { get; init; }

    /// <summary>Billing-system state, verbatim (e.g. <c>active</c>, <c>past_due</c>, <c>canceled</c>).</summary>
    public required string State { get; init; }
    public long? CustomerId { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long? PriceInCents { get; init; }
    public string? Currency { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public string? PaymentCollectionMethod { get; init; }
    public long? BalanceInCents { get; init; }
    public DateTimeOffset? NextBillingAt { get; init; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>
    /// True when the subscription has reached an end-of-life state and no longer represents an
    /// enrolment, so the buyer may subscribe to the same plan again.
    /// </summary>
    public bool HasEnded => SubscriptionStates.IsEnded(State);
}

/// <summary>The eShopOnWeb shopper on whose behalf a subscription operation runs.</summary>
/// <param name="BuyerId">
/// The buyer id — the Identity user name, the same key baskets and orders use. It is stored as the
/// billing customer's <c>reference</c>, which makes customer creation idempotent.
/// </param>
/// <param name="Email">Email address for the billing customer record.</param>
/// <param name="FirstName">Optional billing first name; derived from the email when omitted.</param>
/// <param name="LastName">Optional billing last name; a placeholder is used when omitted.</param>
public sealed record SubscriptionBuyer(string BuyerId, string Email, string? FirstName = null, string? LastName = null);

public sealed record NewBillingCustomer(string Reference, string Email, string FirstName, string LastName);

public sealed record NewBillingSubscription(long CustomerId, string PlanHandle, string Reference);

/// <summary>Outcome of a subscribe request.</summary>
/// <param name="Subscription">The buyer's subscription to the requested plan.</param>
/// <param name="Created">
/// True when this request enrolled the buyer; false when the buyer was already enrolled and the
/// existing subscription is being returned (idempotent replay).
/// </param>
public sealed record SubscribeResult(BillingSubscription Subscription, bool Created);

public static class SubscriptionStates
{
    // Maxio "End of Life" states after which a brand-new signup is appropriate. `on_hold` and
    // `suspended` are deliberately absent: those subscriptions still exist and are expected to
    // resume, so a second signup would double-bill. Unknown states are treated as not ended.
    private static readonly HashSet<string> _ended = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    public static bool IsEnded(string? state) => state is not null && _ended.Contains(state);
}
