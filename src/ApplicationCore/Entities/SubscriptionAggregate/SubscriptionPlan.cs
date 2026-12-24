using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A subscription plan offered by the billing catalog. The values come from the
/// billing system of record; eShopOnWeb does not own plan pricing.
/// </summary>
public record SubscriptionPlan(
    long ProductId,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool RequiresPaymentMethod,
    string? ProductFamilyHandle);

/// <summary>
/// The identity of the eShopOnWeb user used when talking to the billing system.
/// </summary>
public record SubscriptionUser(string Id, string UserName, string Email);

/// <summary>
/// A recurring subscription as reported by the billing system of record.
/// </summary>
public record CustomerSubscription(
    long Id,
    string? Reference,
    string State,
    string? ProductHandle,
    string? ProductName,
    long? PriceInCents,
    string? Currency,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt)
{
    /// <summary>
    /// The next date on which the subscription is expected to bill. Maxio exposes
    /// the end of the current period and the next assessment timestamp; either
    /// can be absent for end-of-life subscriptions.
    /// </summary>
    public DateTimeOffset? NextBillingDate => CurrentPeriodEndsAt ?? NextAssessmentAt;
}

/// <summary>
/// Result of enrolling a user in a plan. <see cref="WasCreated"/> is false when an
/// existing live subscription was found, which makes repeated submissions safe.
/// </summary>
public record SubscriptionEnrollment(CustomerSubscription Subscription, bool WasCreated);
