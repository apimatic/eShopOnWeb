using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequireCreditCard,
    bool Taxable,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? InitialChargeInCents);

public sealed record BillingCustomer(
    long Id,
    string FirstName,
    string LastName,
    string Email,
    string? Reference);

public sealed record BillingSubscription(
    long Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    long? CustomerId)
{
    public DateTimeOffset? NextBillingDate => NextAssessmentAt ?? CurrentPeriodEndsAt;
}

public sealed record SubscriptionUser(
    string UserId,
    string Email,
    string FirstName,
    string LastName);

public sealed record SubscribeResult(BillingSubscription Subscription, bool Created);

public sealed record UserSubscriptionsResult(
    BillingCustomer? Customer,
    IReadOnlyList<BillingSubscription> Subscriptions);
