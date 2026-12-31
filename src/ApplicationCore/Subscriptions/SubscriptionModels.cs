using System;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user who is subscribing.
/// </summary>
public record Subscriber(string UserName, string Email)
{
    /// <summary>
    /// The value that ties this user to their customer record in the billing system. It is derived from
    /// the user name rather than the Identity user id, because ids are regenerated whenever the
    /// in-memory database is recreated, which would orphan the existing billing customer.
    /// </summary>
    public string BillingReference => $"eshoponweb:{UserName.Trim().ToLowerInvariant()}";
}

public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod)
{
    public decimal Price => PriceInCents / 100m;
}

public record BillingCustomer(long Id, string Reference);

public record NewBillingCustomer(string Reference, string FirstName, string LastName, string Email);

public record CustomerSubscription(
    long Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    string Currency,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool CancelAtEndOfPeriod,
    string? PaymentCollectionMethod)
{
    // Terminal states. Anything else (including past_due, on_hold and suspended) is still a
    // subscription the customer holds, so subscribing again must not create a second one.
    private static readonly string[] EndedStates = { "canceled", "expired", "failed_to_create", "trial_ended" };

    public bool HasEnded => EndedStates.Contains(State, StringComparer.OrdinalIgnoreCase);

    public decimal Price => PriceInCents / 100m;

    public DateTimeOffset? NextBillingAt =>
        HasEnded || CancelAtEndOfPeriod ? null : NextAssessmentAt ?? CurrentPeriodEndsAt;
}

public record SubscribeResult(CustomerSubscription Subscription, bool AlreadySubscribed);
